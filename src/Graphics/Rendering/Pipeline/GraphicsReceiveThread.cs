using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using HvRDP.Memory;
using static HvRDP.Graphics.D3D11ComInterop;

namespace HvRDP.Graphics;

// A hardware session has one reader. Its I/O may complete on any pool thread, but
// creating D3D surfaces and querying video support can attach USER state to that
// thread. Switch back before processing the dynamic channel, including activation.
internal sealed class GraphicsReceiveThread : ICriticalNotifyCompletion, IAsyncDisposable
{
    // One pending inbound continuation and one dispatcher request at most.
    private readonly BlockingCollection<Action> _next = new(2);
    private Thread? _thread;
    private readonly TaskCompletionSource _done = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public GraphicsReceiveThread()
    {
        _thread = new Thread(Pump) { IsBackground = true, Name = "HvRDP graphics receive" };
        _thread.UnsafeStart();
    }

    public GraphicsReceiveThread GetAwaiter() => this;
    public bool IsCompleted => Thread.CurrentThread == _thread;
    public void GetResult() { }
    public void OnCompleted(Action continuation) => _next.Add(continuation);
    public void UnsafeOnCompleted(Action continuation) => _next.Add(continuation);

    // A device poll must not move the callback loop onto the receive thread.
    // Both producers await their previous request before submitting another.
    internal Task<T> InvokeAsync<T>(Func<T> action)
    {
        if (IsCompleted) return Task.FromResult(action());
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        _next.Add(() =>
        {
            try { completion.SetResult(action()); }
            catch (Exception error) { completion.SetException(error); }
        });
        return completion.Task;
    }

    private void Pump()
    {
        bool initialized = EnsureLoaded() && CoInitializeEx(COINIT_MULTITHREADED) is S_OK or S_FALSE;
        try
        {
            foreach (var resume in _next.GetConsumingEnumerable())
                resume();
            _done.SetResult();
        }
        catch (Exception error)
        {
            _done.SetException(error);
        }
        finally
        {
            if (initialized) CoUninitialize();
        }
    }

    // Only called once, after the reader and all other session loops have stopped.
    public async ValueTask DisposeAsync()
    {
        _next.CompleteAdding();
        try
        {
            await _done.Task.ConfigureAwait(false);
        }
        finally
        {
            Thread? thread = Interlocked.Exchange(ref _thread, null);
            await WorkerReaper.RunAsync(() =>
            {
                if (thread is not null && Thread.CurrentThread != thread)
                    thread.Join();
                _next.Dispose();
            }).ConfigureAwait(false);
        }
    }
}

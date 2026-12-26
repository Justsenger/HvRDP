using System.Collections.Concurrent;

namespace HvRDP.Transport;

/// <summary>
/// Dedicated non-ThreadPool OS worker thread for live loopback socket, SChannel TLS, and SSPI operations.
/// Isolates per-thread Win32 Winsock/RPC/SSPI TLS handles onto a session-scoped thread so <c>DLL_THREAD_DETACH</c>
/// deterministically releases them upon session disposal instead of retaining them on long-lived ThreadPool workers.
/// </summary>
internal sealed class TransportIoWorker : IDisposable
{
    private readonly BlockingCollection<Action> _queue = new();
    private Thread? _thread;
    private int _disposed;

    public TransportIoWorker(string name)
    {
        _thread = new Thread(Pump)
        {
            IsBackground = true,
            Name = name,
        };
        _thread.UnsafeStart();
    }

    public bool IsCurrentThread => Thread.CurrentThread == Volatile.Read(ref _thread);

    private void Pump()
    {
        try
        {
            foreach (Action work in _queue.GetConsumingEnumerable())
                work();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    public Task<T> RunAsync<T>(Func<T> action)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return Task.FromException<T>(new ObjectDisposedException(nameof(TransportIoWorker)));

        if (IsCurrentThread)
        {
            try
            {
                return Task.FromResult(action());
            }
            catch (Exception ex)
            {
                return Task.FromException<T>(ex);
            }
        }

        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            _queue.Add(() =>
            {
                try
                {
                    completion.TrySetResult(action());
                }
                catch (Exception ex)
                {
                    completion.TrySetException(ex);
                }
            });
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
        {
            return Task.FromException<T>(new ObjectDisposedException(nameof(TransportIoWorker)));
        }

        return completion.Task;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        try
        {
            _queue.CompleteAdding();
        }
        catch (ObjectDisposedException)
        {
        }

        Thread? thread = Interlocked.Exchange(ref _thread, null);
        if (thread is not null && Thread.CurrentThread != thread)
            thread.Join();

        _queue.Dispose();
    }
}

using HvRDP.Memory;

namespace HvRDP.Transport;

/// <summary>
/// Dedicated non-ThreadPool OS worker thread for live loopback socket, SChannel TLS, and SSPI operations.
/// Isolates per-thread Win32 Winsock/RPC/SSPI TLS handles onto a session-scoped thread so <c>DLL_THREAD_DETACH</c>
/// deterministically releases them upon session disposal instead of retaining them on long-lived ThreadPool workers.
/// </summary>
internal sealed class TransportIoWorker : IDisposable
{
    private readonly WorkerQueue _queue = new();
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
        try { _queue.Drain(); }
        catch (ObjectDisposedException) { }
        finally { _queue.Complete(); }
    }

    public Task<T> RunAsync<T>(Func<T> action) =>
        RunCoreAsync(action, TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// Runs <paramref name="action"/> on this dedicated worker and completes inline on this thread so
    /// steady-state frame reads do not bounce through the shared ThreadPool.
    /// </summary>
    public Task<T> RunInlineAsync<T>(Func<T> action) =>
        RunCoreAsync(action, TaskCreationOptions.None);

    public bool Post(Action action) => Volatile.Read(ref _disposed) == 0 && _queue.TryAdd(action);

    private Task<T> RunCoreAsync<T>(Func<T> action, TaskCreationOptions options)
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

        var completion = new TaskCompletionSource<T>(options);
        if (!_queue.TryAdd(() =>
        {
            try { completion.TrySetResult(action()); }
            catch (Exception ex) { completion.TrySetException(ex); }
        }))
            completion.TrySetException(new ObjectDisposedException(nameof(TransportIoWorker)));

        return completion.Task;
    }

    public void Dispose()
    {
        Interlocked.Exchange(ref _disposed, 1);
        _queue.Complete();
        Thread? thread = Volatile.Read(ref _thread);
        if (thread is not null && Thread.CurrentThread != thread)
        {
            thread.Join();
            Interlocked.CompareExchange(ref _thread, null, thread);
        }
    }
}

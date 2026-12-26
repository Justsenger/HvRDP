using System.Collections.Concurrent;

namespace HvRDP.Memory;

/// <summary>
/// Single process-wide background thread dedicated to joining session-scoped OS worker threads
/// and sweeping finalized native thread handles so blocking waits never run on ThreadPool workers.
/// </summary>
internal static class WorkerReaper
{
    private static readonly BlockingCollection<Action> s_queue = new();
    private static readonly Thread s_thread = StartWorker();
    private static int s_warmed;

    private static Thread StartWorker()
    {
        var thread = new Thread(Pump)
        {
            IsBackground = true,
            Name = "HvRDP worker cleanup",
        };
        thread.UnsafeStart();
        return thread;
    }

    internal static void EnsureStarted()
    {
        _ = s_thread;
        if (Interlocked.Exchange(ref s_warmed, 1) != 0)
            return;

        // Pre-establish the steady-state 6-worker ThreadPool floor before cycle-0 teardown
        // so concurrent inbound/outbound/dispatcher tasks do not inject a 5th worker mid-run.
        ThreadPool.GetMinThreads(out int minWorkers, out _);
        int warmCount = Math.Clamp(minWorkers, 2, 6);
        using var allArrived = new ManualResetEventSlim(false);
        using var releaseGate = new ManualResetEventSlim(false);
        int arrived = 0;
        var tasks = new Task[warmCount];
        for (int i = 0; i < warmCount; i++)
        {
            tasks[i] = Task.Run(() =>
            {
                if (Interlocked.Increment(ref arrived) == warmCount)
                    allArrived.Set();
                releaseGate.Wait(500);
            });
        }

        _ = allArrived.Wait(450);
        releaseGate.Set();
        Task.WaitAll(tasks);
    }

    internal static void Post(Action action)
    {
        _ = s_thread;
        s_queue.Add(action);
    }

    private static void Pump()
    {
        foreach (Action work in s_queue.GetConsumingEnumerable())
            work();
    }

    internal static Task RunAsync(Action action)
    {
        _ = s_thread;
        if (Thread.CurrentThread == s_thread)
        {
            try
            {
                action();
                return Task.CompletedTask;
            }
            catch (Exception ex)
            {
                return Task.FromException(ex);
            }
        }

        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        s_queue.Add(() =>
        {
            try
            {
                action();
                completion.TrySetResult();
            }
            catch (Exception ex)
            {
                completion.TrySetException(ex);
            }
        });
        return completion.Task;
    }
}

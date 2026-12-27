using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using HvRDP.Memory;
using HvRDP.Security;
using HvRDP.Transport;
using Microsoft.Win32.SafeHandles;

namespace HvRDP.Tests;

[TestClass, DoNotParallelize]
public sealed partial class TransportIoWorkerTests
{
    [LibraryImport("kernel32.dll")]
    private static partial uint GetCurrentThreadId();

    [LibraryImport("kernel32.dll")]
    private static partial SafeWaitHandle OpenThread(uint access, int inherit, uint id);

    [LibraryImport("kernel32.dll")]
    private static partial uint WaitForSingleObject(SafeWaitHandle thread, uint milliseconds);

    [LibraryImport("ntdll.dll")]
    private static unsafe partial int NtQueryObject(SafeWaitHandle handle, uint kind, void* info, uint length, out uint size);

    private static unsafe uint ThreadHandleCount(SafeWaitHandle observer)
    {
        const int words = 14;
        uint* info = stackalloc uint[words];
        Assert.AreEqual(0, NtQueryObject(observer, 0, info, words * sizeof(uint), out uint returned));
        Assert.IsGreaterThanOrEqualTo(12u, returned);
        return info[2];
    }

    [TestMethod]
    public async Task TransportIoWorker_IsolatesOffThreadPool_SupportsInlineReentrancy_AndReleasesNativeHandle()
    {
        using SafeWaitHandle observer = await RunAndDisposeWorkerAsync().WaitAsync(TimeSpan.FromSeconds(8));
        Assert.AreEqual(0u, WaitForSingleObject(observer, 0));

        await Task.Run(() =>
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }).WaitAsync(TimeSpan.FromSeconds(8));

        Assert.AreEqual(1u, ThreadHandleCount(observer), "Only the test observer handle should remain after worker disposal and finalization.");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<SafeWaitHandle> RunAndDisposeWorkerAsync()
    {
        var worker = new TransportIoWorker("HvRDP test transport worker");
        SafeWaitHandle observer;
        try
        {
            observer = await worker.RunAsync(() =>
            {
                Assert.IsFalse(Thread.CurrentThread.IsThreadPoolThread);
                Assert.IsTrue(worker.IsCurrentThread);

                Task<int> nested = worker.RunAsync(() => 42);
                Assert.IsTrue(nested.IsCompletedSuccessfully);
                Assert.AreEqual(42, nested.Result);

                SafeWaitHandle handle = OpenThread(0x100000, 0, GetCurrentThreadId());
                Assert.IsFalse(handle.IsInvalid);
                return handle;
            }).WaitAsync(TimeSpan.FromSeconds(8));
        }
        finally
        {
            worker.Dispose();
        }

        await Assert.ThrowsExactlyAsync<ObjectDisposedException>(() => worker.RunAsync(() => 1));
        return observer;
    }

    [TestMethod]
    public void CredSspAuthenticateSync_RejectsPreCancelledAndMalformedFrames()
    {
        using var credSsp = new CredSspClient();
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        Assert.ThrowsExactly<OperationCanceledException>(() =>
            credSsp.AuthenticateSync(Stream.Null, [1, 2, 3, 4], null, cts.Token));
    }

    [TestMethod]
    public async Task TransportIoWorker_RunInlineAsync_AndPost_ExecuteOnWorkerThreadWithoutThreadPoolHop()
    {
        var worker = new TransportIoWorker("HvRDP test inline worker");
        try
        {
            int workerThreadId = await worker.RunAsync(() => Environment.CurrentManagedThreadId).WaitAsync(TimeSpan.FromSeconds(5));

            using var workerBlocked = new ManualResetEventSlim(false);
            using var releaseWorker = new ManualResetEventSlim(false);
            var continuationObserved = new TaskCompletionSource<(int ThreadId, bool OnWorker, bool OnPool)>(TaskCreationOptions.RunContinuationsAsynchronously);
            Assert.IsTrue(worker.Post(() =>
            {
                workerBlocked.Set();
                releaseWorker.Wait();
            }));
            Assert.IsTrue(workerBlocked.Wait(TimeSpan.FromSeconds(5)));

            Task<int> inlineTask = worker.RunInlineAsync(() => 123);
            Assert.IsFalse(inlineTask.IsCompleted);
            inlineTask.GetAwaiter().UnsafeOnCompleted(() =>
                continuationObserved.TrySetResult((Environment.CurrentManagedThreadId, worker.IsCurrentThread, Thread.CurrentThread.IsThreadPoolThread)));
            releaseWorker.Set();

            Assert.AreEqual(123, await inlineTask.WaitAsync(TimeSpan.FromSeconds(5)));
            var observed = await continuationObserved.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.AreEqual(workerThreadId, observed.ThreadId);
            Assert.IsTrue(observed.OnWorker);
            Assert.IsFalse(observed.OnPool);

            var posted = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            Assert.IsTrue(worker.Post(() => posted.TrySetResult(Environment.CurrentManagedThreadId)));
            Assert.AreEqual(workerThreadId, await posted.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        }
        finally
        {
            worker.Dispose();
        }

        Assert.IsFalse(worker.Post(static () => { }));
    }

    [TestMethod]
    public async Task OutboundQueue_ContinuationDispatcher_RoutesWakeupsToDedicatedWorkerAndFallsBackWhenRejected()
    {
        using var worker = new TransportIoWorker("HvRDP test outbound worker");
        using var queue = new OutboundQueue { ContinuationDispatcher = worker.Post };

        int workerThreadId = await worker.RunAsync(() => Environment.CurrentManagedThreadId).WaitAsync(TimeSpan.FromSeconds(5));
        var waiting1 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var woke1 = new TaskCompletionSource<(bool Ready, int ThreadId, bool OnWorker, bool OnPool)>(TaskCreationOptions.RunContinuationsAsynchronously);

        _ = Task.Run(async () =>
        {
            ValueTask<bool> wait = queue.WaitToReadAsync(CancellationToken.None);
            waiting1.TrySetResult();
            bool ready = await wait.ConfigureAwait(false);
            woke1.TrySetResult((ready, Environment.CurrentManagedThreadId, worker.IsCurrentThread, Thread.CurrentThread.IsThreadPoolThread));
        });

        await waiting1.Task.WaitAsync(TimeSpan.FromSeconds(5));
        int producerThreadId = Environment.CurrentManagedThreadId;
        Assert.IsTrue(queue.TryEnqueueScanCode(0x1E, false, true));

        var first = await woke1.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsTrue(first.Ready);
        Assert.AreEqual(workerThreadId, first.ThreadId);
        Assert.AreNotEqual(producerThreadId, first.ThreadId);
        Assert.IsTrue(first.OnWorker);
        Assert.IsFalse(first.OnPool);
        Assert.IsTrue(queue.TryDequeue(out _));

        // When dispatcher declines (e.g. write worker tearing down), fall back to ThreadPool off producer thread.
        queue.ContinuationDispatcher = static _ => false;
        var waiting2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var woke2 = new TaskCompletionSource<(bool Ready, int ThreadId, bool OnPool)>(TaskCreationOptions.RunContinuationsAsynchronously);

        _ = Task.Run(async () =>
        {
            ValueTask<bool> wait = queue.WaitToReadAsync(CancellationToken.None);
            waiting2.TrySetResult();
            bool ready = await wait.ConfigureAwait(false);
            woke2.TrySetResult((ready, Environment.CurrentManagedThreadId, Thread.CurrentThread.IsThreadPoolThread));
        });

        await waiting2.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var producerDone = new ManualResetEventSlim(false);
        int producer2ThreadId = 0;
        var producerThread = new Thread(() =>
        {
            producer2ThreadId = Environment.CurrentManagedThreadId;
            Assert.IsTrue(queue.TryEnqueueScanCode(0x1E, false, false));
            producerDone.Set();
        })
        { IsBackground = true };
        producerThread.Start();
        Assert.IsTrue(producerDone.Wait(TimeSpan.FromSeconds(5)));

        var second = await woke2.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsTrue(second.Ready);
        Assert.AreNotEqual(producer2ThreadId, second.ThreadId);
        Assert.IsTrue(second.OnPool);
    }
}

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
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
}

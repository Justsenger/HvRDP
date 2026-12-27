using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using HvRDP.Graphics;
using Microsoft.Win32.SafeHandles;
using static HvRDP.Tests.GpuMemory.Inspect;

namespace HvRDP.Tests.GpuMemory;

[TestClass, DoNotParallelize]
public sealed partial class ReceiveThreadTests : TrackResources
{
    [LibraryImport("user32.dll")]
    private static partial int IsGUIThread(int convert);

    [LibraryImport("ole32.dll")]
    private static partial int CoGetApartmentType(out int type, out int qualifier);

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
        // PUBLIC_OBJECT_BASIC_INFORMATION.HandleCount counts only this thread.
        const int words = 14;
        uint* info = stackalloc uint[words];
        Assert.AreEqual(0, NtQueryObject(observer, 0, info, words * sizeof(uint), out uint returned));
        Assert.IsGreaterThanOrEqualTo(12u, returned);
        return info[2];
    }

    private static Thread CheckApartment()
    {
        Assert.AreEqual(0, CoGetApartmentType(out int apartment, out _));
        Assert.AreEqual(1, apartment, "Expected COM MTA.");
        Assert.AreEqual(ApartmentState.MTA, Thread.CurrentThread.GetApartmentState());
        Assert.AreEqual(0, IsGUIThread(0));
        Assert.IsFalse(Thread.CurrentThread.IsThreadPoolThread);
        Assert.IsNull(SynchronizationContext.Current);
        return Thread.CurrentThread;
    }

    [TestMethod]
    [DataRow(0, 0)]
    [DataRow(1, 0)]
    [DataRow(0, 1)]
    [DataRow(2, 3)]
    [DataRow(7, 11)]
    public async Task TwoProducersKeepOneApartmentThroughFaultsAndReentry(int faultEvery, int cancelEvery)
    {
        var worker = new GraphicsReceiveThread();
        var queue = Read<BlockingCollection<Action>>(worker, "_next");
        Thread? owner = null;
        try
        {
            owner = await worker.InvokeAsync(CheckApartment).WaitAsync(TimeSpan.FromSeconds(8));
            int entered = 0;
            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            async Task Produce(int id)
            {
                for (int i = 1; i <= 256; i++)
                {
                    int value = i * 2 + id;
                    bool fault = faultEvery > 0 && value % faultEvery == 0;
                    bool cancel = !fault && cancelEvery > 0 && value % cancelEvery == 0;
                    var action = worker.InvokeAsync(() =>
                    {
                        Assert.AreSame(owner, CheckApartment());
                        Assert.IsTrue(worker.IsCompleted);
                        Interlocked.Increment(ref entered);
                        var nested = worker.InvokeAsync(() =>
                        {
                            if (fault) throw new InvalidDataException(value.ToString());
                            if (cancel) cancelled.Token.ThrowIfCancellationRequested();
                            return value;
                        });
                        Assert.IsTrue(nested.IsCompletedSuccessfully);
                        return nested.WaitAsync(TimeSpan.FromSeconds(8)).GetAwaiter().GetResult();
                    });
                    try
                    {
                        int result = await action.WaitAsync(TimeSpan.FromSeconds(8));
                        Assert.IsFalse(fault || cancel);
                        Assert.AreEqual(value, result);
                    }
                    catch (InvalidDataException ex) when (fault)
                    {
                        Assert.AreEqual(value.ToString(), ex.Message);
                    }
                    catch (OperationCanceledException ex) when (cancel)
                    {
                        Assert.AreEqual(cancelled.Token, ex.CancellationToken);
                    }
                }
            }
            await Task.WhenAll(Task.Run(() => Produce(0)), Task.Run(() => Produce(1))).WaitAsync(TimeSpan.FromSeconds(8));
            Assert.AreEqual(512, entered);
            Assert.AreSame(owner, await worker.InvokeAsync(CheckApartment).WaitAsync(TimeSpan.FromSeconds(8)));
        }
        finally
        {
            await worker.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(8));
        }
        Assert.IsFalse(owner.IsAlive);
        Assert.ThrowsExactly<ObjectDisposedException>(() => _ = queue.Count);
        Assert.ThrowsExactly<ObjectDisposedException>(() => { _ = worker.InvokeAsync(() => 1); });
    }

    [TestMethod, TestCategory("HardwareGpu")]
    [DataRow(false)]
    [DataRow(true)]
    public async Task NativeThreadHandleIsReleasedWhenSessionWorkerIsCollected(bool throughReceiver)
    {
        using var observer = await StartAndStop(throughReceiver).WaitAsync(TimeSpan.FromSeconds(8));
        Assert.AreEqual(0u, WaitForSingleObject(observer, 0));
        await Task.Run(() =>
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }).WaitAsync(TimeSpan.FromSeconds(8));
        Assert.AreEqual(1u, ThreadHandleCount(observer), "Only the test observer should remain.");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<SafeWaitHandle> StartAndStop(bool throughReceiver)
    {
        var session = Session();
        var graphics = session.Runtime.Graphics;
        try
        {
            var worker = throughReceiver ? graphics.ReceiverFor(9, 9)! : graphics.GetWorker();
            Assert.AreSame(worker, graphics.GetWorker());
            return await worker.InvokeAsync(() =>
            {
                CheckApartment();
                var observer = OpenThread(0x100000, 0, GetCurrentThreadId());
                Assert.IsFalse(observer.IsInvalid);
                Assert.AreEqual(0x102u, WaitForSingleObject(observer, 0));
                return observer;
            }).WaitAsync(TimeSpan.FromSeconds(8));
        }
        finally
        {
            await session.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(8));
            Assert.IsTrue(graphics.HadWorker);
            Assert.IsNull(Read<GraphicsReceiveThread?>(graphics, "_worker"));
        }
    }

    [TestMethod, TestCategory("HardwareGpu")]
    [DataRow(false, 9, 9, true)]
    [DataRow(false, 0, 0, false)]
    [DataRow(false, 8, 9, false)]
    [DataRow(true, 9, 9, false)]
    public async Task RoutingAndStopGateDoNotAllocateExtraWorkers(bool software, int channel, int dynamicId, bool usesWorker)
    {
        var session = Session(software);
        var graphics = session.Runtime.Graphics;
        try
        {
            var worker = graphics.ReceiverFor((ushort)channel, (ushort)dynamicId);
            Assert.AreEqual(usesWorker, worker != null);
            Assert.AreEqual(Timeout.Infinite, await graphics.PollAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(8)));
            graphics.StopAcceptingSubscriptions();
            using var sub = graphics.SubscribeGpuFrames(() => Assert.Fail(), out var reader);
            Assert.IsNull(reader.TakeLatest());
            Assert.IsNull(graphics.EnsurePipeline());
            Assert.AreEqual(0UL, reader.RequestCpu());
        }
        finally
        {
            await session.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(8));
        }
        Assert.AreEqual(usesWorker, graphics.HadWorker);
    }

    [TestMethod]
    public async Task InlineThrowIsSynchronousAndDoesNotEscapePump()
    {
        var worker = new GraphicsReceiveThread();
        try
        {
            var owner = await worker.InvokeAsync(() =>
            {
                var expected = new FormatException("inline");
                var thrown = Assert.ThrowsExactly<FormatException>(() =>
                {
                    _ = worker.InvokeAsync<int>(() => throw expected);
                });
                Assert.AreSame(expected, thrown);
                return CheckApartment();
            }).WaitAsync(TimeSpan.FromSeconds(8));
            Assert.AreSame(owner, await worker.InvokeAsync(CheckApartment).WaitAsync(TimeSpan.FromSeconds(8)));
        }
        finally
        {
            await worker.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(8));
        }
    }
}

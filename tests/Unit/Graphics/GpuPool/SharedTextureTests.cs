using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using HvRDP.Graphics;
using static HvRDP.Tests.GpuMemory.Inspect;

namespace HvRDP.Tests.GpuMemory;

[TestClass, DoNotParallelize, TestCategory("HardwareGpu")]
public sealed class SharedTextureTests : TrackResources
{
    [TestMethod]
    public async Task ResetDuringResizeCannotCommitTexturesFromPreviousDevice()
    {
        using var rig = new TextureRig();
        var pool = rig.Pool;
        int current = Volatile.Read(ref SharedTexturePool.LiveSlots);
        unsafe bool Replace() => pool.Resize(rig.Backend.Device, 32, 24);
        Task<bool> pending;
        bool ready;
        // 拦住换代提交，等四张新纹理分配后再重置。同一适配器也可能重建设备。
        lock (Read<object>(pool, "_poolLock"))
        {
            pending = Task.Run(Replace);
            ready = SpinWait.SpinUntil(() => Volatile.Read(ref SharedTexturePool.LiveSlots) == current + 4,
                TimeSpan.FromSeconds(3));
            pool.ResetDevice(rig.Backend.AdapterLuid);
        }
        bool committed = await pending.WaitAsync(TimeSpan.FromSeconds(8));
        Assert.IsTrue(ready);
        Assert.IsFalse(committed);
        Assert.IsTrue(rig.NeedsResize());
        Assert.AreEqual(current - 4, Volatile.Read(ref SharedTexturePool.LiveSlots));
        rig.Resize();
        using var next = rig.Next(1);
        using var reader = rig.Open(next);
        rig.VerifyPixels(reader);
    }

    [TestMethod]
    [DataRow(0, false)]
    [DataRow(99, false)]
    [DataRow(100, true)]
    [DataRow(101, true)]
    public async Task FourOutstandingKeysApplyDeadlineFromFirstBlockedPublish(int elapsed, bool retire)
    {
        using var rig = new TextureRig();
        using var held = rig.Next(1);
        using var read = rig.Open(held);
        using var second = rig.Next(2);
        using var third = rig.Next(3);
        using var last = rig.Next(4);
        Assert.AreEqual(4, new[] { held.Slot, second.Slot, third.Slot, last.Slot }.Distinct().Count());
        Assert.IsFalse(rig.Publish(30));
        if (elapsed > 100)
            await Task.Delay(110).WaitAsync(TimeSpan.FromSeconds(8));
        Assert.IsFalse(rig.Publish(30UL + (ulong)elapsed, out var callbacks));
        Assert.IsNull(callbacks);
        Assert.AreEqual(4L, rig.Pool.CurrentSequence);
        Assert.AreEqual(retire, rig.NeedsResize());
        if (retire)
        {
            rig.Resize();
            using var next = rig.Next(200);
            using var reopened = rig.Open(next);
            rig.VerifyPixels(read);
            rig.VerifyPixels(reopened);
            Assert.IsGreaterThan(held.Epoch, next.Epoch);
            Assert.IsGreaterThan(last.ReturnKey, next.ReadKey);
        }
        else
        {
            read.Dispose();
            using var next = rig.Next(200);
            Assert.AreEqual(held.Slot, next.Slot);
            Assert.AreEqual(held.Epoch, next.Epoch);
        }
    }

    [TestMethod]
    public void RollingClockRestartsBlockedDeadline()
    {
        using var rig = new TextureRig();
        for (ulong i = 0; i < 4; i++) rig.Next(i).Dispose();
        Assert.IsFalse(rig.Publish(ulong.MaxValue - 20));
        Assert.IsFalse(rig.Publish(1));
        Assert.IsFalse(rig.Publish(100));
        Assert.IsFalse(rig.NeedsResize());
        Assert.IsFalse(rig.Publish(101));
        Assert.IsTrue(rig.NeedsResize());
    }

    [TestMethod]
    [DataRow(1)]
    [DataRow(2)]
    [DataRow(3)]
    public void BlockedReadersDoNotRetireHealthySlots(int blocked)
    {
        using var rig = new TextureRig();
        HashSet<int> occupied = [];
        for (int i = 0; i < blocked; i++)
        {
            using var f = rig.Next((ulong)i);
            Assert.IsTrue(occupied.Add(f.Slot));
        }
        ulong lastKey = 0;
        HashSet<int> active = [];
        for (int i = 0; i < 12; i++)
        {
            using var frame = rig.Next((ulong)(500 * (i + 1)));
            Assert.IsFalse(occupied.Contains(frame.Slot));
            active.Add(frame.Slot);
            Assert.IsGreaterThan(lastKey, frame.ReadKey);
            Assert.IsGreaterThan(frame.ReadKey, frame.ReturnKey);
            lastKey = frame.ReturnKey;
            using var read = rig.Open(frame);
            Assert.IsNull(rig.Pool.TakeLatest());
            Assert.IsFalse(rig.NeedsResize());
        }
        Assert.AreEqual(4 - blocked, active.Count);
    }

    [TestMethod]
    [DataRow("resize")]
    [DataRow("reset")]
    [DataRow("dispose")]
    [DataRow("fallback")]
    [DataRow("unsubscribe")]
    public void DuplicateRemainsReadableAfterProducerRetiresFrame(string transition)
    {
        using var rig = new TextureRig();
        using var old = rig.Next(1);
        using var witness = new HandleWitness(old.TextureHandle.DangerousGetHandle());
        Assert.IsTrue(rig.Publish(2));
        switch (transition)
        {
            case "resize": rig.Resize(); break;
            case "reset": rig.Pool.ResetDevice(9); break;
            case "dispose": rig.Pool.Dispose(); break;
            case "fallback":
                var (epoch, seq) = rig.Pool.RequestCpuFallback();
                Assert.IsGreaterThan(old.Epoch, epoch);
                Assert.AreEqual(2L, seq);
                break;
            case "unsubscribe": Assert.IsTrue(rig.Pool.CloseSubscriber(rig.Subscriber)); break;
        }
        Assert.IsFalse(rig.Pool.IsReadyForTake);
        Assert.IsNull(rig.Pool.TakeLatest());
        using var read = rig.Open(old);
        old.Dispose();
        old.Dispose();
        Assert.IsTrue(old.TextureHandle.IsClosed);
        witness.AssertClosed();
        rig.VerifyPixels(read);
    }

    [TestMethod]
    [DataRow(0, 24)]
    [DataRow(32, 0)]
    [DataRow(-1, 1)]
    [DataRow(1, -1)]
    [DataRow(32, 24)]
    [DataRow(16385, 1)]
    public unsafe void RejectedResizePreservesLiveGeneration(int width, int height)
    {
        using var rig = new TextureRig();
        Assert.IsTrue(rig.Publish(0));
        Assert.IsFalse(rig.Pool.Resize(width == 32 && height == 24 ? null : rig.Backend.Device, width, height));
        Assert.IsFalse(rig.NeedsResize());
        using var pending = rig.Pool.TakeLatest();
        Assert.IsNotNull(pending);
        using var read = rig.Open(pending);
        Assert.AreEqual(1L, pending.Sequence);
    }

    [TestMethod]
    public unsafe void ResizeAfterDisposeCannotAttachAnUncollectableGeneration()
    {
        using var rig = new TextureRig();
        rig.Pool.Dispose();
        try
        {
            bool accepted = rig.Pool.Resize(rig.Backend.Device, 32, 24);
            rig.AssertRetired(accepted);
        }
        finally
        {
            // Reclaim any leaked generation only after measuring it.
            rig.Pool.ResetDevice(0);
        }
    }

    [TestMethod]
    public async Task SingleWinnerAcrossEightSimultaneousReaders()
    {
        using var rig = new TextureRig();
        for (int i = 0; i < 32; i++)
        {
            Assert.IsTrue(rig.Publish((ulong)i));
            var readers = Enumerable.Range(0, 8).Select(_ => Task.Run(rig.Pool.TakeLatest)).ToArray();
            var frames = await Task.WhenAll(readers).WaitAsync(TimeSpan.FromSeconds(8));
            try
            {
                var frame = frames.OfType<HvRdpGpuFrame>().Single();
                Assert.AreEqual((long)i + 1, frame.Sequence);
                using var read = rig.Open(frame);
            }
            finally
            {
                foreach (var item in frames) item?.Dispose();
            }
        }
    }

    private unsafe struct Fault
    {
        internal void** Methods;
        internal int Status;
        internal ulong Attempted;
        internal int ReleaseCalls;
        internal uint Timeout;

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        internal static int Acquire(Fault* self, ulong key, uint timeout)
        {
            self->Attempted = key;
            self->Timeout = timeout;
            return self->Status;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        internal static int Release(Fault* self, ulong key)
        {
            self->ReleaseCalls++;
            return 0;
        }
    }

    // The driver does not guarantee abandonment on managed thread exit.
    // Inject the driver result for just one call, restoring the real COM pointer
    // before any teardown. The reader and all four pool slots are real.
    internal static unsafe void InjectResult(TextureRig rig, HvRdpGpuFrame frame, int status)
    {
        void** methods = stackalloc void*[10];
        methods[8] = (delegate* unmanaged[Stdcall]<Fault*, ulong, uint, int>)&Fault.Acquire;
        methods[9] = (delegate* unmanaged[Stdcall]<Fault*, ulong, int>)&Fault.Release;
        Fault fault = new() { Methods = methods, Status = status, Timeout = uint.MaxValue };
        var slots = rig.Slots;
        object saved = slots.GetValue(frame.Slot)!;
        object slot = slots.GetValue(frame.Slot)!;
        SetPointer(slot, "KeyedMutex", &fault);
        slots.SetValue(slot, frame.Slot);
        try
        {
            Assert.IsFalse(rig.Publish(20));
            Assert.AreEqual(frame.ReturnKey, fault.Attempted);
            Assert.AreEqual(0u, fault.Timeout);
            Assert.AreEqual(0, fault.ReleaseCalls, "AcquireSync did not confirm ownership.");
        }
        finally
        {
            slots.SetValue(saved, frame.Slot);
        }
    }

    [TestMethod]
    [DataRow(0x80, true)]
    [DataRow(0x102, false)]
    [DataRow(unchecked((int)0x887A0005), true)]
    public async Task ReaderExitsWithKeyThenProducerHandlesDriverStatus(int hr, bool invalid)
    {
        using var rig = new TextureRig();
        using var held = rig.Next(1);
        var owner = Task.Factory.StartNew(() => (Thread.CurrentThread, rig.Open(held)),
            CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        var (thread, readLock) = await owner.WaitAsync(TimeSpan.FromSeconds(8));
        using var read = readLock;
        Assert.IsTrue(await Task.Run(() => thread.Join(4000)).WaitAsync(TimeSpan.FromSeconds(8)));
        for (ulong i = 2; i <= 4; i++) rig.Next(i).Dispose();
        InjectResult(rig, held, hr);
        Assert.AreEqual(invalid, rig.NeedsResize());
        Assert.AreEqual(4L, rig.Pool.CurrentSequence);
        if (invalid) rig.Resize();
        else read.Dispose();
        using var next = rig.Next(21);
        Assert.AreEqual(invalid, next.Epoch > held.Epoch);
        using var nextRead = rig.Open(next);
    }
}

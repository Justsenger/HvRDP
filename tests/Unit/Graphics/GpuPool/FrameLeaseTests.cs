using HvRDP.Memory;
using static HvRDP.Tests.GpuMemory.Inspect;

namespace HvRDP.Tests.GpuMemory;

[TestClass, DoNotParallelize]
public sealed class FrameLeaseTests : TrackResources
{
    private static byte[] Image(byte blue, int width = 5, int height = 3)
    {
        byte[] bytes = new byte[width * height * 4];
        for (int i = 0; i < bytes.Length; i += 4)
        {
            bytes[i] = blue;
            bytes[i + 1] = 23;
            bytes[i + 2] = 45;
        }
        return bytes;
    }

    [TestMethod]
    [DataRow(3, 0, false)]
    [DataRow(3, 1, false)]
    [DataRow(3, 2, false)]
    [DataRow(4, 1, false)]
    [DataRow(3, 0, true)]
    [DataRow(4, 2, true)]
    public void StarvationPreservesEachLeaseAndPromotesLatestOnRelease(int count, int release, bool delta)
    {
        using var cpu = new FrameCompositor();
        var held = new List<HvRdpFrame>();
        try
        {
            // One of four slots always backs the pending image. A fourth
            // caller can retain another lease on the same displayed frame.
            for (byte i = 1; i <= 3; i++)
            {
                Assert.IsTrue(cpu.SubmitFrame(Image(i), 5, 3, 20, false));
                using var front = cpu.ProduceNextFrame();
                Assert.IsNotNull(front);
                held.Add(front.Retain());
            }
            if (count == 4) held.Add(held[0].Retain());
            Assert.AreEqual(3, held.Select(f => f.PixelPointer).Distinct().Count());
            for (byte i = 4; i <= 6; i++)
            {
                Assert.IsTrue(cpu.SubmitFrameRegions(Image(i), 5, 3, 20, false, [new(1, 1, 3, 2)], !delta));
                Assert.IsNull(cpu.ProduceNextFrame());
            }
            for (int i = 0; i < held.Count; i++)
            {
                Assert.AreEqual(0L, (long)held[i].PixelPointer & 63);
                Pixel(held[i], 1, 1, i % 3 + 1);
            }
            held[release].Dispose();
            held[release].Dispose();
            using var next = cpu.ProduceNextFrame();
            Assert.IsNotNull(next);
            Assert.AreEqual(4L, next.Sequence);
            Assert.AreEqual(3L, next.BaseSequence);
            Assert.AreEqual(!delta, next.IsFullFrame);
            Pixel(next, 1, 1, 6);
            Pixel(next, 4, 2, delta ? 3 : 6);
            cpu.Dispose();
            for (int i = 0; i < held.Count; i++)
                if (i != release) Pixel(held[i], 1, 1, i % 3 + 1);
        }
        finally
        {
            foreach (var lease in held) lease.Dispose();
        }
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(1)]
    [DataRow(2)]
    [DataRow(3)]
    public unsafe void OnlyReturnedSlotCanBeReusedAndCloseWaitsForLastReference(int index)
    {
        var pool = new FrameLeasePool();
        var signal = pool.AvailableWaitHandle.SafeWaitHandle;
        var held = new List<FrameBufferSlot>();
        try
        {
            for (int i = 0; i < 4; i++)
            {
                var slot = pool.TryTakeSlot();
                Assert.IsNotNull(slot);
                held.Add(slot);
                Assert.IsTrue(slot.EnsureCapacity(63 + i));
                Assert.IsTrue(slot.EnsureUnderlayCapacity(12));
                Assert.AreEqual(0L, (long)slot.Pixels & 63);
                slot.Pixels[62 + i] = (byte)(i + 1);
            }
            Assert.IsNull(pool.TryTakeSlot());
            var released = held[index];
            held.RemoveAt(index);
            released.Release();
            Assert.IsFalse(released.TryRetain());
            Assert.IsTrue(pool.AvailableWaitHandle.WaitOne(0));
            Assert.IsFalse(pool.AvailableWaitHandle.WaitOne(0));
            var recycled = pool.TryTakeSlot();
            Assert.IsNotNull(recycled);
            held.Add(recycled);
            Assert.AreSame(released, recycled);
            Assert.AreEqual(1, recycled.RefCount);
            pool.Close();
            pool.Close();
            Assert.IsNull(pool.TryTakeSlot());
            Assert.IsFalse(signal.IsClosed);
            foreach (var slot in held)
                Assert.AreEqual((byte)(slot.SlotIndex + 1), slot.Pixels[62 + slot.SlotIndex]);
        }
        finally
        {
            pool.Close();
            foreach (var slot in held) slot.Release();
        }
        Assert.IsTrue(signal.IsClosed);
        foreach (var slot in held)
        {
            Assert.IsTrue(slot.Pixels == null && slot.CursorUnderlay == null);
            Assert.AreEqual(0, slot.Capacity + slot.UnderlayCapacity);
        }
    }

    [TestMethod]
    [DataRow(-1, false)]
    [DataRow(0, false)]
    [DataRow(63, true)]
    [DataRow(64, true)]
    [DataRow(65, true)]
    [DataRow(HvRdpLimits.MaxFrameBufferBytes + 1, false)]
    [DataRow(int.MaxValue, false)]
    public unsafe void GrowthInvalidatesHistoryOnlyOnSuccessfulReallocation(int size, bool accepted)
    {
        var pool = new FrameLeasePool();
        var slot = pool.TryTakeSlot()!;
        try
        {
            Assert.IsTrue(slot.EnsureCapacity(64));
            slot.ValidPixelSeq = 4;
            slot.ValidWidth = 4;
            slot.ValidHeight = 4;
            slot.Pixels[63] = 99;
            nint old = (nint)slot.Pixels;
            Assert.AreEqual(accepted, slot.EnsureCapacity(size));
            if (accepted && size > 64)
            {
                Assert.AreNotEqual(old, (nint)slot.Pixels);
                Assert.AreEqual(0UL, slot.ValidPixelSeq);
                Assert.AreEqual(0, slot.ValidWidth + slot.ValidHeight);
                Assert.IsFalse(new ReadOnlySpan<byte>(slot.Pixels, size).ContainsAnyExcept((byte)0));
            }
            else
            {
                Assert.AreEqual(old, (nint)slot.Pixels);
                Assert.AreEqual(4UL, slot.ValidPixelSeq);
                Assert.AreEqual((byte)99, slot.Pixels[63]);
            }
        }
        finally
        {
            slot.Release();
            pool.Close();
        }
    }

    [TestMethod]
    [DataRow(19, 60, false)]
    [DataRow(20, 59, false)]
    [DataRow(20, 60, true)]
    [DataRow(24, 67, false)]
    [DataRow(24, 68, true)]
    [DataRow(int.MaxValue, 60, false)]
    [DataRow(int.MinValue, 60, false)]
    public void SubmitChecksLastVisibleByteWithoutRequiringLastRowPadding(int stride, int size, bool valid)
    {
        using var cpu = new FrameCompositor();
        var source = new byte[size];
        source[^4] = 123;
        Assert.AreEqual(valid, cpu.SubmitFrame(source, 5, 3, stride, true));
        using var frame = cpu.CaptureLatestFrame();
        Assert.AreEqual(valid, frame != null);
        if (valid)
        {
            Assert.AreEqual(60, frame!.ByteLength);
            Pixel(frame, 4, 0, 123, 0, 0);
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ManyIndependentRetainsSurviveConcurrentDisposeOfOneLease(bool closeFirst)
    {
        using var cpu = new FrameCompositor();
        Assert.IsTrue(cpu.SubmitFrame(Image(81), 5, 3, 20, false));
        using var original = cpu.CaptureLatestFrame();
        Assert.IsNotNull(original);
        using var copy = original.Retain();
        if (closeFirst) cpu.Dispose();
        var workers = Enumerable.Range(0, 8).Select(_ => Task.Run(() =>
        {
            for (int i = 0; i < 256; i++)
            {
                using var independent = copy.Retain();
                original.Dispose();
                Pixel(independent, 4, 2, 81);
                Assert.AreEqual(copy.PixelPointer, independent.PixelPointer);
            }
        })).ToArray();
        await Task.WhenAll(workers).WaitAsync(TimeSpan.FromSeconds(8));
        Assert.ThrowsExactly<ObjectDisposedException>(() => _ = original.PixelPointer);
        Assert.ThrowsExactly<ObjectDisposedException>(() => _ = original.Pixels.Length);
        Assert.ThrowsExactly<ObjectDisposedException>(() => original.Retain());
        Pixel(copy, 0, 0, 81);
    }
}

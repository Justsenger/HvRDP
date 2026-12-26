using HvRDP.Codecs;
using HvRDP.Memory;

namespace HvRDP.Tests;

[TestClass]
public sealed class FrameAndInputPrimitivesTests
{
    [TestMethod]
    public void CheckedRect_RejectsIntegerOverflowsAndOutOfBounds()
    {
        Assert.IsFalse(CheckedRect.TryValidate(int.MaxValue, 0, 2, 2, 1920, 1080, out _));
        Assert.IsFalse(CheckedRect.TryValidate(-1, 0, 10, 10, 1920, 1080, out _));
        Assert.IsFalse(CheckedRect.TryValidate(1900, 1000, 21, 80, 1920, 1080, out _));
        Assert.IsTrue(CheckedRect.TryValidate(1900, 1000, 20, 80, 1920, 1080, out var valid));
        Assert.AreEqual(new HvRdpRect(1900, 1000, 1920, 1080), valid);

        // 8192 * 8192 * 4 = 256 MiB > MaxFrameBufferBytes (~64 MiB)
        Assert.IsFalse(CheckedRect.TryValidateSurface(8192, 8192, HvRdpLimits.MaxFrameBufferBytes, out _, out _));
        // 3840 * 2160 * 4 = 33,177,600 <= MaxFrameBufferBytes
        Assert.IsTrue(CheckedRect.TryValidateSurface(3840, 2160, HvRdpLimits.MaxFrameBufferBytes, out int stride, out int total));
        Assert.AreEqual(3840 * 4, stride);
        Assert.AreEqual(3840 * 2160 * 4, total);
    }

    [TestMethod]
    public void Region16_PreservesExactLShapeWithoutGapCoverage()
    {
        var region = new Region16();
        region.UnionRect(new HvRdpRect(0, 0, 64, 32));
        region.UnionRect(new HvRdpRect(0, 32, 32, 64));

        Assert.AreEqual(new HvRdpRect(0, 0, 64, 64), region.Extents);
        Assert.AreEqual(2, region.Count);
        Assert.AreEqual(new HvRdpRect(0, 0, 64, 32), region.Rectangles[0]);
        Assert.AreEqual(new HvRdpRect(0, 32, 32, 64), region.Rectangles[1]);

        // Intersecting against bottom-right quadrant [32..64, 32..64] must be completely empty!
        var clipped = new Region16();
        region.IntersectRect(new HvRdpRect(32, 32, 64, 64), clipped);
        Assert.IsTrue(clipped.IsEmpty);

        // Adding the missing quadrant coalesces the entire 64x64 into 1 single rectangle.
        region.UnionRect(new HvRdpRect(32, 32, 64, 64));
        Assert.AreEqual(1, region.Count);
        Assert.AreEqual(new HvRdpRect(0, 0, 64, 64), region.Rectangles[0]);
    }

    [TestMethod]
    public void FrameLeasePool_AlignsAllocationsTo64BytesAndOutlivesCompositorDisposal()
    {
        long baselineBytes = FrameLeasePool.TotalAllocatedUnmanagedBytes;
        long baselineAllocs = FrameLeasePool.ActiveUnmanagedAllocations;

        HvRdpFrame? retainedOutsideSession;
        using (var compositor = new FrameCompositor(initialNativeCursorMode: true))
        {
            byte[] src = new byte[16 * 16 * 4];
            for (int i = 0; i < src.Length; i += 4)
            {
                src[i + 0] = 0x11;
                src[i + 1] = 0x22;
                src[i + 2] = 0x33;
                src[i + 3] = 0x00; // Alpha 0 in source must become 0xFF in output
            }

            Assert.IsTrue(compositor.SubmitFrame(src, 16, 16, 16 * 4, bottomUp: false));
            using var delivered = compositor.ProduceNextFrame();
            Assert.IsNotNull(delivered);
            Assert.AreEqual(0L, delivered.PixelPointer & 63L, "Frame unmanaged memory must be 64-byte aligned.");
            Assert.AreEqual((byte)0x11, delivered.Pixels[0]);
            Assert.AreEqual((byte)0xFF, delivered.Pixels[3]);

            retainedOutsideSession = delivered.Retain();
        }

        // Compositor is now disposed! Retained frame must still be 100% readable and immutable.
        Assert.IsTrue(FrameLeasePool.TotalAllocatedUnmanagedBytes > baselineBytes);
        Assert.AreEqual((byte)0x11, retainedOutsideSession.Pixels[0]);
        Assert.AreEqual((byte)0x22, retainedOutsideSession.Pixels[1]);
        Assert.AreEqual((byte)0x33, retainedOutsideSession.Pixels[2]);
        Assert.AreEqual((byte)0xFF, retainedOutsideSession.Pixels[3]);

        retainedOutsideSession.Dispose();

        Assert.AreEqual(baselineBytes, FrameLeasePool.TotalAllocatedUnmanagedBytes);
        Assert.AreEqual(baselineAllocs, FrameLeasePool.ActiveUnmanagedAllocations);
    }

    [TestMethod]
    public void FrameCompositor_BottomUpFlipAndSoftwareCursorDynamicToggle()
    {
        using var compositor = new FrameCompositor(initialNativeCursorMode: false);

        // 4x4 bottom-up image: bottom row (srcY=3) becomes top row (dstY=0).
        byte[] bottomUp = new byte[4 * 4 * 4];
        for (int i = 0; i < bottomUp.Length; i++)
            bottomUp[i] = (byte)(i + 1);

        Assert.IsTrue(compositor.SubmitFrame(bottomUp, 4, 4, 16, bottomUp: true));
        using (var f0 = compositor.ProduceNextFrame())
        {
            Assert.IsNotNull(f0);
            Assert.AreEqual((byte)49, f0.Pixels[0]);
            Assert.AreEqual((byte)255, f0.Pixels[3]);
        }

        // Set 1x1 opaque red software cursor at (1, 1)
        byte[] cursorPx = [0x00, 0x00, 0xEE, 0xFF];
        Assert.IsTrue(compositor.SetCursorShape(cursorPx, 1, 1, 0, 0, out bool changed) && changed);
        compositor.SetCursorPosition(1, 1);

        using (var fBaked = compositor.ProduceNextFrame())
        {
            Assert.IsNotNull(fBaked);
            int idx = (1 * 4 + 1) * 4;
            Assert.AreEqual((byte)0xEE, fBaked.Pixels[idx + 2]);
        }

        // Toggling NativeCursorMode false -> true must immediately erase software cursor and emit native cursor!
        compositor.NativeCursorMode = true;
        Assert.IsTrue(compositor.TryPopPendingNativeCursor(out var nativeCursor));
        Assert.IsNotNull(nativeCursor);
        Assert.IsFalse(nativeCursor.IsHidden);

        using (var fErased = compositor.ProduceNextFrame())
        {
            Assert.IsNotNull(fErased);
            int idx = (1 * 4 + 1) * 4;
            // Top-down y=1 corresponds to bottom-up srcY=2 => offset (2*4+1)*4 = 36 => values 37,38,39,255
            Assert.AreEqual((byte)39, fErased.Pixels[idx + 2]);
        }

        // Toggling NativeCursorMode true -> false must immediately repaint software cursor without a new host frame!
        compositor.NativeCursorMode = false;
        using (var fRepainted = compositor.ProduceNextFrame())
        {
            Assert.IsNotNull(fRepainted);
            int idx = (1 * 4 + 1) * 4;
            Assert.AreEqual((byte)0xEE, fRepainted.Pixels[idx + 2]);
        }
    }

    [TestMethod]
    public void BoundedInputQueue_ScanCodeNormalization_OobRelease_AndMoveCoalescing()
    {
        using var queue = new BoundedInputQueue();

        // 0x36 (RShift) and 0x45 (NumLock) strip Extended=true
        Assert.IsTrue(queue.TryEnqueueScanCode(0x36, extended: true, down: true));
        Assert.IsTrue(queue.TryEnqueueScanCode(0x45, extended: true, down: true));
        Assert.IsTrue(queue.TryEnqueueScanCode(0x4D, extended: true, down: true)); // Right Arrow keeps Extended=true

        Assert.IsTrue(queue.TryDequeue(out var c1) && c1.Input.Code == 0x36 && !c1.Input.Extended);
        Assert.IsTrue(queue.TryDequeue(out var c2) && c2.Input.Code == 0x45 && !c2.Input.Extended);
        Assert.IsTrue(queue.TryDequeue(out var c3) && c3.Input.Code == 0x4D && c3.Input.Extended);

        // Out-of-bounds move/down rejected, out-of-bounds button-UP accepted and clamped
        Assert.IsFalse(queue.TryEnqueueAbsolutePointer(1200, 900, HvRdpPointerButton.None, down: false, wheel: 0, 1024, 768));
        Assert.IsFalse(queue.TryEnqueueAbsolutePointer(1200, 900, HvRdpPointerButton.Left, down: true, wheel: 0, 1024, 768));
        Assert.IsTrue(queue.TryEnqueueAbsolutePointer(1200, 900, HvRdpPointerButton.Left, down: false, wheel: 0, 1024, 768));
        Assert.IsTrue(queue.TryDequeue(out var upCmd) && upCmd.Input.X == 1023 && upCmd.Input.Y == 767 && !upCmd.Input.Down);

        // Pure move coalescing never overwrites key events
        Assert.IsTrue(queue.TryEnqueueAbsolutePointer(10, 20, HvRdpPointerButton.None, false, 0, 1024, 768));
        Assert.IsTrue(queue.TryEnqueueAbsolutePointer(50, 60, HvRdpPointerButton.None, false, 0, 1024, 768));
        Assert.AreEqual(1, queue.Count);
        Assert.IsTrue(queue.TryEnqueueScanCode(0x1E, extended: false, down: true));
        Assert.IsTrue(queue.TryEnqueueRelativePointer(30000, -30000, HvRdpPointerButton.None, false, 0, 1024, 768));
        Assert.IsTrue(queue.TryEnqueueRelativePointer(10000, -10000, HvRdpPointerButton.None, false, 0, 1024, 768));
        Assert.AreEqual(3, queue.Count);

        Assert.IsTrue(queue.TryDequeue(out var absMove) && absMove.Input.X == 50 && absMove.Input.Y == 60);
        Assert.IsTrue(queue.TryDequeue(out var keyCmd) && keyCmd.Input.Code == 0x1E);
        Assert.IsTrue(queue.TryDequeue(out var relMove) && relMove.Input.DeltaX == short.MaxValue && relMove.Input.DeltaY == short.MinValue);
    }

    [TestMethod]
    public void CaptureFormat_RoundTripsPacketsAndFrameHashes()
    {
        byte[] sha = HvRdpCaptureFormat.ComputeBgraSha256([1, 2, 3, 255]);
        var doc = new HvRdpCaptureFormat.CaptureDocument(
            "CaptureRoundTrip",
            1024,
            768,
            EnhancedMode: true,
            [new HvRdpCaptureFormat.PacketRecord(HvRdpPacketDirection.Inbound, HvRdpPacketLayer.Rdpgfx, "rdpgfx", [0xAA, 0xBB])],
            [new HvRdpCaptureFormat.FrameHashRecord(1, 1024, 768, sha)]);

        using var ms = new MemoryStream();
        HvRdpCaptureFormat.Write(ms, doc);
        ms.Position = 0;

        var parsed = HvRdpCaptureFormat.Read(ms);
        Assert.AreEqual("CaptureRoundTrip", parsed.Description);
        Assert.AreEqual(1, parsed.Packets.Count);
        Assert.AreEqual("rdpgfx", parsed.Packets[0].Tag);
        CollectionAssert.AreEqual(new byte[] { 0xAA, 0xBB }, parsed.Packets[0].Payload);
        Assert.AreEqual(1, parsed.FrameHashes.Count);
        CollectionAssert.AreEqual(sha, parsed.FrameHashes[0].Sha256);
    }
}

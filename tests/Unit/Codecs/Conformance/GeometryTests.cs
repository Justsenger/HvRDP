using HvRDP.Codecs;
using HvRDP.Graphics;
using HvRDP.Memory;
using HvRDP.Protocol;
using static HvRDP.Tests.CodecsConformance.Samples;

namespace HvRDP.Tests.CodecsConformance;

[TestClass]
public sealed class GeometryTests
{
    [TestMethod]
    [DataRow(2, 1, 9, 3, 47, 185, true)]
    [DataRow(2, 1, 9, 3, 47, 184, false)]
    [DataRow(2, 1, 9, 3, 44, 176, true)]
    [DataRow(2, 1, 9, 3, 43, 176, false)]
    [DataRow(0, 0, 1, 1, 4, 4, true)]
    [DataRow(0, 0, 1, 1, 4, 3, false)]
    [DataRow(1, 1, 0, 1, 9, 18, false)]
    [DataRow(1, 1, 1, 0, 9, 18, false)]
    [DataRow(-1, 0, 1, 1, 9, 18, false)]
    [DataRow(0, -1, 1, 1, 9, 18, false)]
    [DataRow(int.MaxValue, 0, 2, 1, int.MaxValue, int.MaxValue, false)]
    [DataRow(0, int.MaxValue, 1, 2, 4, int.MaxValue, false)]
    [DataRow(0, 0, 536870911, 1, int.MaxValue, int.MaxValue, true)]
    [DataRow(0, 0, 536870912, 1, int.MaxValue, int.MaxValue, false)]
    public void WindowEndsAtLastVisibleByte(int x, int y, int w, int h, int stride, int size, bool fits)
    {
        Assert.AreEqual(fits, CheckedRect.TryComputeBufferWindow(x, y, w, h, stride, size,
            out int offset, out int count));
        Assert.AreEqual(fits ? y * stride + x * 4 : 0, offset);
        Assert.AreEqual(fits ? w * 4 : 0, count);
    }

    [TestMethod]
    [DataRow(0, 0, 1, 1)]
    [DataRow(63, 63, 1, 1)]
    [DataRow(0, 0, 64, 64)]
    [DataRow(15, 31, 49, 33)]
    [DataRow(0, 63, 64, 2)]
    [DataRow(63, 0, 2, 64)]
    [DataRow(64, 0, 1, 64)]
    [DataRow(0, 64, 64, 1)]
    public void SizeAndExclusiveBoundsAgreeAtTileEdges(int x, int y, int w, int h)
    {
        bool fits = x + w <= 64 && y + h <= 64;
        Assert.AreEqual(fits, CheckedRect.TryValidate(x, y, w, h, 64, 64, out var sized));
        Assert.AreEqual(fits, CheckedRect.TryValidateBounds(x, y, x + w, y + h, 64, 64, out var bounded));
        Assert.AreEqual(fits ? new HvRdpRect(x, y, x + w, y + h) : default, sized);
        Assert.AreEqual(sized, bounded);
        bool visible = x < 64 && y < 64;
        Assert.AreEqual(visible, CheckedRect.TryClamp(x, y, x + w, y + h, 64, 64, out var clipped));
        Assert.AreEqual(visible ? new HvRdpRect(x, y, Math.Min(x + w, 64), Math.Min(y + h, 64)) : default, clipped);
    }

    [TestMethod]
    [DataRow(0, 0, 64, 64)]
    [DataRow(8, 1, 40, 48)]
    [DataRow(9, 0, 23, 47)]
    [DataRow(63, 63, 65, 65)]
    [DataRow(64, 0, 100, 64)]
    [DataRow(0, 64, 64, 65)]
    public void IntersectReplacesDestinationAndPreservesDisconnectedBands(int l, int t, int r, int b)
    {
        HvRdpRect[] input = [new(0, 0, 9, 64), new(0, 47, 64, 64), new(23, 3, 40, 11), new(4, 4, 6, 6)];
        var src = new Region16();
        var dst = new Region16();
        dst.SetRect(new(0, 0, 100, 100));
        foreach (var rect in input) src.UnionRect(rect);
        src.IntersectRect(new(l, t, r, b), dst);
        var counts = new int[64, 64];
        foreach (var piece in dst.Rectangles)
        {
            Assert.IsTrue(piece.IsWithin(64, 64));
            for (int y = piece.Top; y < piece.Bottom; y++)
                for (int x = piece.Left; x < piece.Right; x++) counts[y, x]++;
        }
        int total = 0;
        for (int y = 0; y < 64; y++)
        for (int x = 0; x < 64; x++)
        {
            bool covered = (x < 9 || y >= 47 || (x >= 23 && x < 40 && y >= 3 && y < 11))
                && x >= l && x < r && y >= t && y < b;
            Assert.AreEqual(covered ? 1 : 0, counts[y, x], $"({x},{y})");
            total += counts[y, x];
        }
        Assert.AreEqual(total == 0, dst.IsEmpty);
        Assert.AreEqual(dst.IsEmpty, dst.Extents.IsEmpty);
        Assert.AreEqual(new HvRdpRect(0, 0, 64, 64), src.Extents);
    }

    [TestMethod]
    [DataRow(65, 33, 17, 9)]
    [DataRow(17, 9, 65, 33)]
    [DataRow(9, 17, 17, 9)]
    public async Task CaptureDuringResizeSeesOnlyCompleteFrames(int oldW, int oldH, int w, int h)
    {
        using var compositor = new FrameCompositor();
        var acknowledgments = new List<uint>();
        int signals = 0;
        var bridge = new FastPathUpdateBridge(compositor, () => signals++, () => (w, h), acknowledgments.Add);
        byte[] original = Enumerable.Repeat((byte)255, oldW * oldH * 4).ToArray();
        Assert.IsTrue(compositor.SubmitFrame(original, oldW, oldH, oldW * 4, false));
        Assert.IsTrue(compositor.PromotePendingToFront());

        SurfaceBitsCommand Strip(int left, int right, byte value) =>
            new(left, 0, right, h, 32, 0, right - left, h,
                Enumerable.Repeat(value, (right - left) * h * 4).ToArray());
        int middle = w / 2;
        byte[] expected = Write(writer =>
        {
            for (int i = 0; i < w * h; i++)
                writer.Write(i % w < middle ? 0xFF333333u : 0xFF777777u);
        });
        bridge.OnSurfaceFrameMarker(true, 77);
        bridge.OnSurfaceBits(Strip(0, middle, 0x33));
        bridge.OnSurfaceBatchEnd();
        Assert.AreEqual(0, signals);
        using var held = await Task.Run(compositor.CaptureLatestFrame);
        Assert.IsNotNull(held);
        Assert.AreEqual((oldW, oldH), (held.Width, held.Height));
        CollectionAssert.AreEqual(original, held.Pixels.ToArray());

        // The second reader may acquire the front lock on either side of the end marker.
        var read = Task.Run(compositor.CaptureLatestFrame);
        bridge.OnSurfaceBits(Strip(middle, w, 0x77));
        bridge.OnSurfaceFrameMarker(false, 77);
        using var raced = await read;
        Assert.IsNotNull(raced);
        bool old = raced.Sequence == held.Sequence;
        Assert.AreEqual(old ? (oldW, oldH) : (w, h), (raced.Width, raced.Height));
        CollectionAssert.AreEqual(old ? original : expected, raced.Pixels.ToArray());
        using var next = compositor.CaptureLatestFrame();
        Assert.IsNotNull(next);
        Assert.AreEqual((w, h), (next.Width, next.Height));
        CollectionAssert.AreEqual(expected, next.Pixels.ToArray());
        CollectionAssert.AreEqual(original, held.Pixels.ToArray());
        CollectionAssert.AreEqual(new uint[] { 77 }, acknowledgments);
        Assert.AreEqual(1, signals);
    }
}

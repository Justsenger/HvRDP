using HvRDP.Graphics;
using HvRDP.Memory;
using HvRDP.Protocol;
using static HvRDP.Tests.CodecsConformance.Samples;

namespace HvRDP.Tests.CodecsConformance;

[TestClass]
public sealed class FastPathTests
{
    private static void Send(FastPathCodec codec, FastPathUpdateBridge bridge, int kind, byte[] data,
        Action? betweenFragments = null)
    {
        const int limit = 16001;
        for (int pos = 0; pos < data.Length; pos += limit)
        {
            int count = Math.Min(limit, data.Length - pos);
            bool last = pos + count == data.Length;
            int fragment = pos == 0 ? (last ? 0 : 2) : (last ? 1 : 3);
            byte[] frame = Write(w =>
            {
                int length = count + 6;
                w.Write((byte)0);
                w.Write((byte)(128 | (length >> 8)));
                w.Write((byte)length);
                w.Write((byte)(kind | (fragment << 4)));
                w.Words(count);
                w.Write(data, pos, count);
            });
            codec.ProcessFastPathOutputFrame(frame, 3, null, bridge);
            if (!last) betweenFragments?.Invoke();
        }
    }

    private static byte[] Shape(int bpp, int width, int height, int hotX, int hotY,
        byte[] xor, byte[] and, bool large = false, int index = 255) => Write(w =>
    {
        if (large || bpp != 24) w.Words(bpp);
        w.Words(index, hotX, hotY, width, height);
        if (large)
        {
            w.Write(and.Length);
            w.Write(xor.Length);
        }
        else w.Words(and.Length, xor.Length);
        w.Write(xor);
        w.Write(and);
    });

    [TestMethod]
    [DataRow(1, 1)]
    [DataRow(24, 1)]
    [DataRow(32, 1)]
    [DataRow(1, 384)]
    [DataRow(24, 384)]
    [DataRow(32, 384)]
    public void MinimumAndMaximumPointerMasksPublishOnce(int bpp, int size)
    {
        bool large = size == 384;
        int mono = (size + 15) / 16 * 2;
        int pitch = bpp == 1 ? mono : (size * (bpp / 8) + 1) / 2 * 2;
        byte[] xor = Enumerable.Repeat((byte)255, size * pitch).ToArray();
        byte[] and = new byte[mono * size];
        int signals = 0;
        using var compositor = new FrameCompositor();
        var bridge = new FastPathUpdateBridge(compositor, () => signals++, () => (1, 1), _ => { });
        var packet = Shape(bpp, size, size, size - 1, size - 1, xor, and, large);
        Send(new(), bridge, large ? 12 : bpp == 24 ? 9 : 11, packet,
            () => Assert.IsFalse(compositor.TryPopPendingNativeCursor(out _)));
        Assert.AreEqual(1, signals);
        Assert.IsTrue(compositor.TryPopPendingNativeCursor(out var cursor));
        Assert.IsNotNull(cursor);
        Assert.AreEqual((size, size, size - 1, size - 1), (cursor.Width, cursor.Height, cursor.HotX, cursor.HotY));
        Assert.AreEqual(size * size * 4, cursor.Pixels.Length);
        Assert.IsFalse(cursor.Pixels.Span.ContainsAnyExcept((byte)255));
    }

    [TestMethod]
    [DataRow(0, 1)]
    [DataRow(1, 0)]
    [DataRow(385, 384)]
    [DataRow(384, 385)]
    public void InvalidDimensionsDoNotReplacePointer(int width, int height)
    {
        using var compositor = new FrameCompositor();
        var bridge = new FastPathUpdateBridge(compositor, () => { }, () => (3, 3), _ => { });
        var codec = new FastPathCodec();
        Send(codec, bridge, 11, Shape(32, 1, 1, 0, 0, [3, 4, 5, 255], []));
        var error = Assert.ThrowsExactly<HvRdpProtocolException>(() =>
            Send(codec, bridge, 12, Shape(32, width, height, 0, 0, [], [], large: true)));
        Assert.AreEqual(HvRdpErrorCode.QuotaExceeded, error.ErrorCode);
        Assert.IsTrue(compositor.TryPopPendingNativeCursor(out var cursor));
        Assert.IsNotNull(cursor);
        CollectionAssert.AreEqual(new byte[] { 3, 4, 5, 255 }, cursor.Pixels.ToArray());
    }

    [TestMethod]
    [DataRow(2, 1, 2, 1)]
    [DataRow(3, 1, 0, 1)]
    [DataRow(2, 2, 2, 0)]
    [DataRow(65535, 65535, 0, 0)]
    public void HotspotResetsOnlyInvalidAxisAndSurvivesCache(int x, int y, int expectedX, int expectedY)
    {
        using var compositor = new FrameCompositor();
        var bridge = new FastPathUpdateBridge(compositor, () => { }, () => (3, 2), _ => { });
        var codec = new FastPathCodec();
        Send(codec, bridge, 9, Shape(24, 3, 2, x, y, new byte[20], []));
        Send(codec, bridge, 11, Shape(1, 1, 1, 0, 0, [128, 0], [], index: 0));
        Send(codec, bridge, 10, [255, 0]);
        Assert.IsTrue(compositor.TryPopPendingNativeCursor(out var cursor));
        Assert.IsNotNull(cursor);
        Assert.AreEqual((3, 2, expectedX, expectedY), (cursor.Width, cursor.Height, cursor.HotX, cursor.HotY));
        Assert.IsFalse(compositor.TryPopPendingNativeCursor(out _));
    }

    [TestMethod]
    [DataRow(1)]
    [DataRow(7)]
    [DataRow(8)]
    [DataRow(9)]
    [DataRow(15)]
    [DataRow(16)]
    [DataRow(17)]
    public void MonoMasksAreTopDownAndIgnoreWordPadding(int width)
    {
        int pitch = (width + 15) / 16 * 2;
        byte[] xor = new byte[4 * pitch], and = new byte[4 * pitch];
        Array.Fill(xor, (byte)255, pitch, pitch);
        Array.Fill(xor, (byte)255, 3 * pitch, pitch);
        Array.Fill(and, (byte)255, 2 * pitch, 2 * pitch);
        var result = FastPathCodec.ConvertPointerMasksToBgra32(width, 4, 1, xor, and);
        byte[] expected = Write(w =>
        {
            foreach (uint color in new[] { 0xFF000000u, 0xFFFFFFFFu, 0u })
                for (int x = 0; x < width; x++) w.Write(color);
            for (int x = 0; x < width; x++) w.Write(x % 2 == 1 ? 0xFFFFFFFFu : 0xFF000000u);
        });
        CollectionAssert.AreEqual(expected, result);
    }

    [TestMethod]
    public void MonoBitsCrossByteBoundaryWithMostSignificantBitFirst()
    {
        byte[] result = FastPathCodec.ConvertPointerMasksToBgra32(9, 1, 1, [1, 128], [0x80, 0]);
        byte[] expected = Write(w =>
        {
            w.Write(0);
            for (int i = 1; i <= 6; i++) w.Write(0xFF000000u);
            w.Write(0xFFFFFFFFu);
            w.Write(0xFFFFFFFFu);
        });
        CollectionAssert.AreEqual(expected, result);
    }

    [TestMethod]
    [DataRow(1, 11, 12)]
    [DataRow(1, 12, 11)]
    [DataRow(24, 155, 12)]
    [DataRow(24, 156, 11)]
    [DataRow(32, 203, 12)]
    [DataRow(32, 204, 11)]
    public void ShortFinalMaskRowReportsProtocolViolation(int bpp, int xorLength, int andLength)
    {
        var error = Assert.ThrowsExactly<HvRdpProtocolException>(() =>
            FastPathCodec.ConvertPointerMasksToBgra32(17, 3, bpp, new byte[xorLength], new byte[andLength]));
        Assert.AreEqual(HvRdpErrorCode.ProtocolViolation, error.ErrorCode);
    }

    [TestMethod]
    [DataRow(24)]
    [DataRow(32)]
    public void TransparentMaskHidesNativePointer(int bpp)
    {
        using var compositor = new FrameCompositor();
        var bridge = new FastPathUpdateBridge(compositor, () => { }, () => (3, 2), _ => { });
        byte[] xor = new byte[bpp == 24 ? 20 : 24];
        byte[] and = [0xE0, 0, 0xE0, 0];
        byte[] pixels = FastPathCodec.ConvertPointerMasksToBgra32(3, 2, bpp, xor, and);
        CollectionAssert.AreEqual(new byte[24], pixels);
        Send(new(), bridge, bpp == 24 ? 9 : 11, Shape(bpp, 3, 2, 2, 1, xor, and));
        Assert.IsTrue(compositor.TryPopPendingNativeCursor(out var cursor));
        Assert.AreSame(HvRdpCursorUpdate.Hidden, cursor);
    }

    [TestMethod]
    public void Color24ReversesRowsAndSkipsAlignmentByte()
    {
        byte[] result = FastPathCodec.ConvertPointerMasksToBgra32(1, 2, 24,
            [1, 2, 3, 0xA5, 7, 8, 9, 0x5A], [0x80, 0, 0, 0]);
        CollectionAssert.AreEqual(new byte[] { 7, 8, 9, 255, 0, 0, 0, 0 }, result);
    }

    [TestMethod]
    public void Color32AlphaDetectionIncludesLastPixelOfLastRow()
    {
        byte[] result = FastPathCodec.ConvertPointerMasksToBgra32(2, 2, 32,
            [1, 2, 3, 0, 7, 8, 9, 0, 255, 255, 255, 0, 4, 5, 6, 127], [0, 0, 128, 0]);
        CollectionAssert.AreEqual(new byte[] { 255, 255, 255, 255, 4, 5, 6, 127, 1, 2, 3, 0, 7, 8, 9, 0 }, result);
    }

    [TestMethod]
    [DataRow(0, 0, 383)]
    [DataRow(4, 2, 0)]
    [DataRow(2, 1, 1)]
    public void ResizingSoftwareCursorRestoresOldPixels(int x, int y, int hot)
    {
        using var compositor = new FrameCompositor(initialNativeCursorMode: false);
        var bridge = new FastPathUpdateBridge(compositor, () => { }, () => (5, 3), _ => { });
        var codec = new FastPathCodec();
        byte[] initial = Write(w =>
        {
            for (int i = 0; i < 15; i++) w.Write(Bgra(i, i + 1, i + 2));
        });
        Assert.IsTrue(compositor.SubmitFrame(initial, 5, 3, 20, false));
        Send(codec, bridge, 8, [(byte)x, 0, (byte)y, 0]);
        var large = Shape(32, 384, 384, hot, hot, Enumerable.Repeat((byte)255, 384 * 384 * 4).ToArray(), [], true);
        Send(codec, bridge, 12, large);
        using var held = compositor.ProduceNextFrame();
        Assert.IsNotNull(held);
        byte[] expected = initial.ToArray();
        for (int row = 0; row < 3; row++)
        for (int col = 0; col < 5; col++)
        {
            if ((uint)(col - x + hot) < 384 && (uint)(row - y + hot) < 384)
                expected.AsSpan(4 * (row * 5 + col), 4).Fill(255);
        }
        CollectionAssert.AreEqual(expected, held.Pixels.ToArray());

        Send(codec, bridge, 9, Shape(24, 1, 1, 0, 0, [10, 20, 30, 0xA5], []));
        using (var small = compositor.ProduceNextFrame())
        {
            Assert.IsNotNull(small);
            byte[] next = initial.ToArray();
            new byte[] { 10, 20, 30 }.CopyTo(next, (y * 5 + x) * 4);
            CollectionAssert.AreEqual(next, small.Pixels.ToArray());
        }
        bridge.OnPointerHidden();
        using var restored = compositor.ProduceNextFrame();
        Assert.IsNotNull(restored);
        CollectionAssert.AreEqual(initial, restored.Pixels.ToArray());
        CollectionAssert.AreEqual(expected, held.Pixels.ToArray());
    }

    private static byte[] Bitmap(int bpp, int flags, byte[] data, int left, int top) => Write(w =>
    {
        w.Words(1, 1, left, top, left + 2, top + 1, 3, 2, bpp, flags, data.Length + (flags == 1 ? 8 : 0));
        if (flags == 1) w.Words(0, data.Length, 3 * (bpp / 8), 6 * (bpp / 8));
        w.Write(data);
    });

    [TestMethod]
    [DataRow(24, 0)]
    [DataRow(32, 0)]
    [DataRow(24, 1)]
    [DataRow(24, 1025)]
    [DataRow(32, 1)]
    [DataRow(32, 1025)]
    public void LegacyBitmapClipsBottomUpSourceToLastDesktopPixel(int bpp, int flags)
    {
        using var compositor = new FrameCompositor();
        int dispatches = 0;
        var bridge = new FastPathUpdateBridge(compositor, () => dispatches++, () => (5, 4), _ => { });
        byte[] source = (bpp, flags) switch
        {
            (_, 0) => [.. new byte[12], 7, 8, 9, .. new byte[9]],
            (24, _) => [0x63, 1, 2, 3, 0x63, 7, 8, 9],
            _ => [0x20, 3, 3, 3, 9, 9, 9, 2, 2, 2, 8, 8, 8, 1, 1, 1, 7, 7, 7]
        };
        Send(new(), bridge, 1, Bitmap(bpp, flags, source, 4, 3));
        using var frame = compositor.ProduceNextFrame();
        Assert.IsNotNull(frame);
        Assert.AreEqual(1, dispatches);
        byte[] expected = Write(w =>
        {
            for (int i = 0; i < 19; i++) w.Write(0xFF000000u);
            w.Write(Bgra(7, 8, 9));
        });
        CollectionAssert.AreEqual(expected, frame.Pixels.ToArray());
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(1)]
    [DataRow(1025)]
    public void ShortBitmapPayloadDoesNotDispatch(int flags)
    {
        using var compositor = new FrameCompositor();
        int dispatches = 0;
        var bridge = new FastPathUpdateBridge(compositor, () => dispatches++, () => (3, 2), _ => { });
        byte[] bitmap = Bitmap(24, flags, new byte[24], 0, 0);
        var error = Assert.ThrowsExactly<HvRdpProtocolException>(() => Send(new(), bridge, 1, bitmap[..^1]));
        Assert.AreEqual(HvRdpErrorCode.ProtocolViolation, error.ErrorCode);
        Assert.AreEqual(0, dispatches);
        Assert.IsNull(compositor.ProduceNextFrame());
    }
}

using HvRDP.Codecs;
using HvRDP.Graphics;
using HvRDP.Memory;
using HvRDP.Protocol;
using static HvRDP.Tests.CodecsConformance.GuardedFrame;
using static HvRDP.Tests.CodecsConformance.Samples;

namespace HvRDP.Tests.CodecsConformance;

[TestClass]
public sealed class ClassicRemoteFxTests
{
    private static byte[] Tile(int column, short dc)
    {
        // A single run followed by one nonzero LL delta uses the common run mode.
        var coefficients = new short[4096];
        coefficients[4032] = dc;
        byte[] y = ProgressiveTestEncoder.EncodeRlgr1Simple(coefficients);
        return Block(0xCAC3, Write(w =>
        {
            w.Write(new byte[3]);
            w.Words(column, 0, y.Length, 1, 1);
            w.Write(y);
            w.Words(0);
        }));
    }

    private static byte[] TwoTiles(int mode)
    {
        byte[] tiles = [.. Tile(0, -24), .. Tile(1, 27)];
        byte[] set = Write(w =>
        {
            w.Words(1, 0xCAC2, 0, 0);
            w.Write((byte)1);
            w.Write((byte)64);
            w.Words(2);
            w.Write(tiles.Length);
            w.Write(new byte[] { 0x66, 0x66, 0x66, 0x66, 0x66 });
            w.Write(tiles);
        });
        byte[] region = Write(w =>
        {
            w.Words(1);
            w.Write((byte)0);
            w.Words(2, 1, 1, 3, 4, 61, 2, 67, 10, 0xCAC1, 1);
        });
        return [
            .. Block(0xCCC0, [0xCA, 0xAC, 0xCC, 0xCA, 0, 1]),
            .. Block(0xCCC1, [1, 1, 0, 1]),
            .. Block(0xCCC2, [1, 0, 128, 0, 64, 0]),
            .. Block(0xCCC3, [1, 255, 0, 64, 0, 2, mode == 1 ? (byte)2 : (byte)8]),
            .. Block(0xCCC4, [1, 0, 0, 0, 0, 0, 1, 0]),
            .. Block(0xCCC6, region), .. Block(0xCCC7, set), .. Block(0xCCC5, [1, 0])
        ];
    }

    private static bool Covered(int x, int y) =>
        (x is >= 1 and < 4 && y is >= 1 and < 5) || (x >= 61 && y is >= 2 and < 12);

    private static uint Color(int x) => x < 64 ? 0xFF686868 : 0xFF9B9B9B;

    [TestMethod]
    [DataRow(1, 63, false)]
    [DataRow(1, 64, true)]
    [DataRow(1, 65, false)]
    [DataRow(3, 63, true)]
    [DataRow(3, 64, false)]
    [DataRow(3, 65, true)]
    [DataRow(3, 127, true)]
    public void TruncatedEndDoesNotCommitThenRetryClipsAcrossTiles(int mode, int width, bool keep)
    {
        var d = new RemoteFxDecoder();
        var f = new GuardedFrame(width, 9);
        var dirty = new Region16();
        bool Decode(byte[] data) => d.TryDecode(data, f.Bytes, f.Stride, keep, f.Right, f.Bottom, Left, Top, dirty);
        byte[] packet = TwoTiles(mode);
        Assert.IsFalse(Decode(packet[..^1]));
        Assert.IsTrue(dirty.IsEmpty);
        f.Verify();
        Assert.IsTrue(Decode(packet));
        for (int y = 0; y < f.Height; y++)
            for (int x = 0; x < width; x++)
                if (Covered(x, y)) f.Set(x, y, Color(x), keep);
        f.Verify();
        Assert.AreEqual(new HvRdpRect(Left + 1, Top + 1, f.Right, f.Bottom), dirty.Extents);
        Assert.AreEqual(3 * 4 + (width - 61) * 7, dirty.Rectangles.ToArray().Sum(r => r.Width * r.Height));
    }

    [TestMethod]
    [DataRow(RdpActivationAndPdu.CodecIdRemoteFx)]
    [DataRow(RdpActivationAndPdu.CodecIdImageRemoteFx)]
    public void AlignedScratchIsClippedAgainAtCommandEdge(byte codec)
    {
        const int w = 69, h = 10;
        using var compositor = new FrameCompositor();
        byte[] initial = Write(writer =>
        {
            for (int i = 0; i < w * h; i++) writer.Write(0xFF5AA55Au);
        });
        Assert.IsTrue(compositor.SubmitFrame(initial, w, h, w * 4, false));
        Assert.IsTrue(compositor.PromotePendingToFront());
        int signals = 0;
        var bridge = new FastPathUpdateBridge(compositor, () => signals++, () => (w, h), _ => { });
        bridge.OnSurfaceBits(new SurfaceBitsCommand(1, 1, 66, 8, 32, codec, 128, 64, TwoTiles(3)));
        Assert.AreEqual(0, signals);
        bridge.OnSurfaceBatchEnd();
        bridge.OnSurfaceBatchEnd();
        Assert.AreEqual(1, signals);
        using var frame = compositor.ProduceNextFrame();
        Assert.IsNotNull(frame);
        byte[] expected = Write(writer =>
        {
            for (int y = -1; y < h - 1; y++)
                for (int x = -1; x < w - 1; x++)
                    writer.Write(x < 65 && y < 7 && Covered(x, y) ? Color(x) : 0xFF5AA55Au);
        });
        CollectionAssert.AreEqual(expected, frame.Pixels.ToArray());
    }
}

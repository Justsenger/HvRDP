using HvRDP.Codecs;
using static HvRDP.Tests.CodecsConformance.GuardedFrame;
using static HvRDP.Tests.CodecsConformance.Samples;

namespace HvRDP.Tests.CodecsConformance;

[TestClass]
public sealed class PlaneTests
{
    private static uint Color(int y, int co, int cg, int alpha, int loss, bool reverse)
    {
        // Sign-extend only after scaling and reducing modulo 256.
        int Signed(int value) => ((value * (1 << (loss - 1)) + 128) & 255) - 128;
        int orange = Signed(co) * (reverse ? -1 : 1);
        int green = Signed(cg);
        return Bgra(y - green - orange, y + green, y - green + orange, alpha);
    }

    private static bool Ns(NsCodecDecoder decoder, byte[] input, int w, int h, GuardedFrame f,
        bool alpha = true, bool flip = false) =>
        decoder.TryDecompress(input, w, h, f.Bytes, f.Stride, Left, Top, f.Right, f.Bottom, alpha, flip);

    private static bool Planar(PlanarDecoder decoder, byte[] input, int w, int h, GuardedFrame f,
        bool alpha = true, bool flip = false) =>
        decoder.TryDecompress(input, w, h, f.Bytes, f.Stride, Left, Top, f.Right, f.Bottom, alpha, flip);

    [TestMethod]
    [DataRow(1)]
    [DataRow(2)]
    [DataRow(3)]
    [DataRow(4)]
    [DataRow(7)]
    [DataRow(8)]
    [DataRow(9)]
    [DataRow(15)]
    [DataRow(16)]
    [DataRow(17)]
    [DataRow(31)]
    [DataRow(32)]
    [DataRow(33)]
    [DataRow(63)]
    [DataRow(64)]
    [DataRow(65)]
    [DataRow(127)]
    [DataRow(128)]
    [DataRow(255)]
    public void NsColorLanesAndOddSubsampledRows(int width)
    {
        var decoder = new NsCodecDecoder();
        foreach (bool sub in new[] { false, true })
        foreach (bool flip in new[] { false, true })
            CheckNs(decoder, width, 5, sub, flip, 1, width, 5);
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(1)]
    [DataRow(2)]
    [DataRow(3)]
    [DataRow(4)]
    [DataRow(5)]
    [DataRow(6)]
    [DataRow(7)]
    [DataRow(8)]
    public void NsLossAndBottomRightClip(int loss)
    {
        var decoder = new NsCodecDecoder();
        foreach (bool sub in new[] { false, true })
            CheckNs(decoder, 19, 9, sub, true, loss, 17, 7);
    }

    private static void CheckNs(NsCodecDecoder decoder, int width, int height, bool sub, bool flip,
        int loss, int visibleWidth, int visibleHeight)
    {
        int pitch = sub ? (width + 7) / 8 * 8 : width;
        int cw = sub ? pitch / 2 : width, ch = sub ? (height + 1) / 2 : height;
        byte[] input = NsPacket(loss, sub, Plane(pitch, height, 0), Plane(cw, ch, 1),
            Plane(cw, ch, 2), Plane(width, height, 3));
        var f = new GuardedFrame(visibleWidth, visibleHeight, sub ? (byte)0x5A : (byte)0xA5);
        bool valid = loss is >= 1 and <= 7;
        bool ok = Ns(decoder, input, width, height, f, flip: flip);
        if (valid)
        {
            f.Paint((x, y) =>
            {
                int sy = flip ? height - 1 - y : y;
                int u = sub ? x / 2 : x, v = sub ? sy / 2 : sy;
                return Color(Sample(x, sy, 0), Sample(u, v, 1), Sample(u, v, 2), Sample(x, sy, 3), loss, false);
            });
        }
        f.Verify($"NS loss={loss}, sub={sub}, flip={flip}");
        Assert.AreEqual(valid, ok);
    }

    [TestMethod]
    [DataRow(0, -1)]
    [DataRow(1, -1)]
    [DataRow(2, -1)]
    [DataRow(3, -1)]
    [DataRow(0, 1)]
    [DataRow(1, 1)]
    [DataRow(2, 1)]
    [DataRow(3, 1)]
    public void NsOddPlaneLengthMustFitOrDecodeFully(int plane, int delta)
    {
        // 9x5 samples occupy 16x5 luma, two 8x3 chroma planes and 9x5 alpha.
        int[] sizes = [80, 24, 24, 45];
        sizes[plane] += delta;
        byte[][] planes = sizes.Select(n => Enumerable.Range(0, n).Select(i => (byte)i).ToArray()).ToArray();
        var f = new GuardedFrame(9, 5);
        Assert.IsFalse(Ns(new(), NsPacket(1, true, planes[0], planes[1], planes[2], planes[3]), 9, 5, f));
        f.Verify();
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(1)]
    [DataRow(2)]
    [DataRow(3)]
    [DataRow(4)]
    public void NsRunAcrossRowsNeedsFourTrailingLiterals(int literals)
    {
        var f = new GuardedFrame(7, 3);
        byte[] tail = [0, 1, 254, 255];
        byte[] y = [73, 73, 15, .. tail[..literals]];
        bool ok = Ns(new(), NsPacket(1, false, y, new byte[21], new byte[21], []), 7, 3, f);
        if (literals == 4)
        {
            f.Paint((x, row) =>
            {
                int i = row * 7 + x;
                int gray = i < 17 ? 73 : tail[i - 17];
                return Bgra(gray, gray, gray);
            });
        }
        f.Verify();
        Assert.AreEqual(literals == 4, ok);
    }

    [TestMethod]
    [DataRow(1)]
    [DataRow(2)]
    [DataRow(3)]
    [DataRow(4)]
    [DataRow(7)]
    [DataRow(8)]
    [DataRow(9)]
    [DataRow(15)]
    [DataRow(16)]
    [DataRow(17)]
    [DataRow(31)]
    [DataRow(32)]
    [DataRow(33)]
    [DataRow(63)]
    [DataRow(64)]
    [DataRow(65)]
    [DataRow(127)]
    [DataRow(128)]
    [DataRow(255)]
    public void PlanarColorWithAndWithoutAlpha(int width)
    {
        var decoder = new PlanarDecoder();
        foreach (bool alpha in new[] { true, false })
        foreach (bool keep in new[] { true, false })
        foreach (bool sub in new[] { false, true })
        {
            const int h = 5;
            int cw = sub ? (width + 1) / 2 : width, ch = sub ? 3 : h;
            byte[] input = [(byte)(1 + (alpha ? 0 : 32) + (sub ? 8 : 0)),
                .. alpha ? Plane(width, h, 3) : Array.Empty<byte>(),
                .. Plane(width, h, 0), .. Plane(cw, ch, 1), .. Plane(cw, ch, 2)];
            var f = new GuardedFrame(width, h, alpha ? (byte)0xA5 : (byte)0x5A);
            Assert.IsTrue(Planar(decoder, input, width, h, f, keep, flip: sub));
            f.Paint((x, row) =>
            {
                int y = sub ? h - row - 1 : row;
                int u = sub ? x / 2 : x, v = sub ? y / 2 : y;
                return Color(Sample(x, y, 0), Sample(u, v, 1), Sample(u, v, 2),
                    alpha && keep ? Sample(x, y, 3) : 255, 1, !alpha);
            });
            f.Verify($"alpha={alpha}, dstHasAlpha={keep}, sub={sub}");
        }
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(1)]
    [DataRow(2)]
    [DataRow(3)]
    [DataRow(4)]
    [DataRow(5)]
    [DataRow(6)]
    [DataRow(7)]
    public void PlanarLossClipsAfterVerticalFlip(int loss)
    {
        const int w = 17, h = 5;
        var f = new GuardedFrame(9, 3);
        byte[] input = [(byte)loss, .. Plane(w, h, 3), .. Plane(w, h, 0), .. Plane(w, h, 1), .. Plane(w, h, 2)];
        Assert.IsTrue(Planar(new(), input, w, h, f, flip: true));
        f.Paint((x, row) =>
        {
            int y = h - 1 - row;
            int v = Sample(x, y, 0), co = Sample(x, y, 1), cg = Sample(x, y, 2), a = Sample(x, y, 3);
            return loss == 0 ? Bgra(cg, co, v, a) : Color(v, co, cg, a, loss, false);
        });
        f.Verify();
    }

    [TestMethod]
    [DataRow(0, 0)]
    [DataRow(0, 1)]
    [DataRow(0, 2)]
    [DataRow(0, 3)]
    [DataRow(16, 0)]
    [DataRow(16, 1)]
    [DataRow(16, 2)]
    [DataRow(16, 3)]
    [DataRow(32, 2)]
    [DataRow(48, 2)]
    [DataRow(41, 2)]
    public void PlanarStopsOneByteBeforePlaneEnd(int header, int plane)
    {
        int length = (header & 16) == 0 ? 15 : 6;
        byte[] literal = [0x14, 77, 0x14, 1, 0x14, 2];
        byte[] body = (header & 16) == 0 ? new byte[60] : [.. literal, .. literal, .. literal, .. literal];
        int end = (header & 8) == 0 ? (plane + 1) * length : 15 + 2 * (3 * 2);
        var f = new GuardedFrame(5, 3);
        Assert.IsFalse(Planar(new(), [(byte)header, .. body[..(end - 1)]], 5, 3, f));
        f.Verify();
    }

    [TestMethod]
    [DataRow(16, false)]
    [DataRow(31, true)]
    [DataRow(32, false)]
    [DataRow(47, true)]
    public void PlanarExtendedRunsCarrySignedDeltasAcrossRows(int run, bool flip)
    {
        int w = run + 1;
        byte code = (byte)(run < 32 ? ((run - 16) << 4) + 1 : ((run - 32) << 4) + 2);
        byte[] Channel(byte start, byte delta) => [0x10, start, code, 0x10, delta, code];
        byte[] input = [0x30, .. Channel(0, 1), .. Channel(255, 2), .. Channel(128, 255)];
        var f = new GuardedFrame(w, 2);
        Assert.IsTrue(Planar(new(), input, w, 2, f, flip: flip));
        f.Paint((_, y) => (y == 0) != flip ? Bgra(128, 255, 0) : Bgra(0, 0, 255));
        f.Verify();
    }
}

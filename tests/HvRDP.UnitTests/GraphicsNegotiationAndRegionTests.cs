using System.Buffers.Binary;
using HvRDP.Channels;
using HvRDP.Codecs;
using HvRDP.Graphics.D3D11;
using HvRDP.Memory;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace HvRDP.UnitTests;

public sealed unsafe partial class M2D3D11AndRdpgfxTests
{
    [TestMethod]
    public void NegotiationIntersectsLocalAndConfirmedCodecs()
    {
        foreach (var mode in Enum.GetValues<HvRdpQualityMode>())
        for (int mask = 0; mask < 8; mask++)
        {
            bool h264 = (mask & 3) == 0, hevc = (mask & 5) == 0;
            bool avc = mode != HvRdpQualityMode.Quality && h264;
            var pdu = RdpgfxChannel.BuildCapsAdvertisePdu(mode, h264, hevc, out var caps);
            Assert.AreEqual(avc ? 15 : 14, caps.Count);
            Assert.AreEqual(avc ? 202 : 178, pdu.Length);
            Assert.AreEqual(avc, caps.Any(c => c.Version == RdpgfxCapVersions.V101));
            foreach (var cap in caps)
            {
                Assert.AreEqual(avc && cap.Version >= RdpgfxCapVersions.V100,
                    RdpgfxChannel.ChannelInstance.AllowsAvc(cap, 0));
                if (cap.Version == RdpgfxCapVersions.V101)
                {
                    Assert.AreEqual(16u, cap.DataLength);
                    Assert.AreEqual(0u, cap.Flags);
                    Assert.IsTrue(RdpgfxChannel.ChannelInstance.AllowsAvc(cap, 1));
                }
                else
                {
                    Assert.IsFalse(RdpgfxChannel.ChannelInstance.AllowsAvc(cap, RdpgfxCapsFlags.AvcDisabled));
                }
                if (cap.Version == RdpgfxCapVersions.V81)
                    Assert.IsFalse(RdpgfxChannel.ChannelInstance.AllowsAvc(cap, RdpgfxCapsFlags.Avc420Enabled));
                Assert.AreEqual(hevc && mode != HvRdpQualityMode.Quality && cap.Version >= RdpgfxCapVersions.V112,
                    (cap.Flags & RdpgfxCapsFlags.HevcEnable) != 0);
            }
        }
    }

    [TestMethod]
    [DataRow(7u, 0, true)]
    [DataRow(8u, 0, false)]
    [DataRow(7u, 1, false)]
    [DataRow(7u, 2, false)]
    [DataRow(7u, 3, false)]
    public void ProgressiveUsesEarlierTilesOnlyFromThisFrameAndSurface(uint laterFrame, int reset, bool reuse)
    {
        // One surface, two updates in a frame. The second clip straddles the shared tile edge.
        var first = ProgressiveDecoder.EncodeSimpleFrameForTest(
            Enumerable.Repeat((byte)20, 64 * 64 * 4).ToArray(), [new(0, 0, 52, 64)]);
        var second = ProgressiveDecoder.EncodeSimpleFrameForTest(
            Enumerable.Repeat((byte)220, 64 * 64 * 4).ToArray(), [new(52, 8, 96, 48)]);
        second[34 + 18 + 8 + 5 + 9] = 1;
        var decoder = new ProgressiveDecoder();
        var dst = Enumerable.Repeat((byte)88, 128 * 64 * 4).ToArray();
        var dirty = new Region16();
        Assert.IsTrue(decoder.TryDecompress(1, 7, first, dst, 512, false, 128, 64, 0, 0, dirty));
        Assert.AreNotEqual((byte)88, dst[0]);
        Assert.AreEqual((byte)88, dst[52 * 4]);
        if (reset == 1)
            decoder.DeleteSurfaceContext(1);
        if (reset == 3)
        {
            byte[] malformed = [.. first, 0];
            Assert.IsFalse(decoder.TryDecompress(1, 7, malformed, dst, 512, false, 128, 64, 0, 0, dirty));
            Assert.AreEqual((byte)88, dst[52 * 4]);
        }
        ushort surface = reset == 2 ? (ushort)2 : (ushort)1;
        Assert.IsTrue(decoder.TryDecompress(surface, laterFrame, second, dst, 512, false, 128, 64, 0, 0, dirty));
        Assert.AreEqual(reuse ? dst[0] : (byte)88, dst[12 * 512 + 60 * 4]);
        Assert.AreNotEqual((byte)88, dst[12 * 512 + 64 * 4]);
        Assert.AreEqual((byte)88, dst[7 * 512 + 60 * 4]);
        Assert.AreEqual((byte)88, dst[48 * 512 + 60 * 4]);
        Assert.AreEqual((byte)88, dst[12 * 512 + 96 * 4]);
        Assert.AreEqual(reuse ? 52 : 64, dirty.Extents.Left);
        Assert.AreEqual(96, dirty.Extents.Right);
        Assert.AreEqual(8, dirty.Extents.Top);
        Assert.AreEqual(48, dirty.Extents.Bottom);
    }

    [TestMethod]
    public void DecoderNeedsInputIsDistinctFromFailureAndRecoveryIsBounded()
    {
        using var decoder = new DxgiVideoMftDecoder();
        decoder.CheckDecodeResult(0);
        decoder.CheckDecodeResult(1);
        Assert.IsNull(decoder.FirstFailureHResult);
        int status = unchecked((int)0x80004005);
        decoder.ObserveResult(status);
        decoder.ObserveResult(-1);
        var error = Assert.ThrowsExactly<HvRdpProtocolException>(() => decoder.CheckDecodeResult(-1));
        Assert.AreEqual(HvRdpErrorCode.CodecError, error.ErrorCode);
        Assert.AreEqual(status, ((DxgiVideoMftDecoder.VideoDecodeFailure)error.InnerException!).Status);
        using var compositor = new FrameCompositor();
        using var pipeline = new GfxSurfacePipeline(compositor, () => { }, _ => { }, forceSoftwareRendering: true);
        Assert.IsTrue(pipeline.DisableFailedVideoDecoders());
        pipeline.ResetConnection();
        Assert.IsFalse(pipeline.CanDecodeH264);
        Assert.IsFalse(pipeline.CanDecodeHevc);
        Assert.IsFalse(pipeline.DisableFailedVideoDecoders());
    }

    [TestMethod]
    [DataRow(8u, false, true)]
    [DataRow(8u, true, true)]
    [DataRow(9u, false, false)]
    public void ProgressiveClipOnlyContextUsesCurrentSurfaceFrame(uint id, bool deleteOrigin, bool reuse)
    {
        // A second encoding context in the same graphics frame carries a clip
        // but no tiles. The preceding update excluded that strip from its draw.
        static byte[] Encode(byte gray, HvRdpRect clip) => ProgressiveDecoder.EncodeSimpleFrameForTest(
            Enumerable.Repeat(gray, 64 * 64 * 4).ToArray(), [clip]);
        var first = Encode(20, new(0, 0, 64, 8));
        var region = Encode(220, new(13, 8, 53, 42));
        byte[] clipOnly = [.. region[..65], .. region[^6..]];
        BinaryPrimitives.WriteUInt32LittleEndian(clipOnly.AsSpan(36), 31);
        clipOnly.AsSpan(46, 6).Clear(); // numTiles, tileDataSize
        var decoder = new ProgressiveDecoder();
        var dst = Enumerable.Repeat((byte)88, 64 * 64 * 4).ToArray();
        var dirty = new Region16();
        bool Draw(uint frame, uint context, byte[] packet) =>
            decoder.TryDecompress(0, frame, packet, dst, 256, false, 64, 64, 0, 0, dirty, context);
        Assert.IsTrue(Draw(8, 2, first));
        Assert.AreNotEqual((byte)88, dst[0]);
        if (deleteOrigin) decoder.DeleteEncodingContext(0, 2);
        Assert.IsTrue(Draw(id, 3, clipOnly));
        Assert.AreEqual(reuse ? dst[0] : (byte)88, dst[8 * 256 + 13 * 4]);
        Assert.AreEqual((byte)88, dst[8 * 256 + 12 * 4]);
        Assert.AreEqual((byte)88, dst[42 * 256 + 13 * 4]);
        if (reuse)
        {
            Assert.AreEqual(13, dirty.Extents.Left);
            Assert.AreEqual(53, dirty.Extents.Right);
            Assert.IsTrue(Draw(id, 4, Encode(220, new(0, 0, 64, 8))));
            Assert.IsTrue(Draw(id, 3, clipOnly));
            Assert.AreEqual(dst[0], dst[8 * 256 + 13 * 4]);
        }
    }

    [TestMethod]
    [DataRow(0, 32)]
    [DataRow(0, 8)]
    [DataRow(64, 80)]
    public void ProgressivePairsEachRegionWithItsOwnPixels(int offset, int start)
    {
        static byte[] Encode(byte gray, HvRdpRect rect)
            => ProgressiveDecoder.EncodeSimpleFrameForTest(Enumerable.Repeat(gray, 64 * 64 * 4).ToArray(), [rect]);
        var a = Encode(20, new(0, 0, 16, 64));
        var b = Encode(220, new(start, 0, start + 16, 64));
        b[34 + 18 + 8 + 5 + 9] = (byte)(offset / 64);
        byte[] both = [.. a[..^6], .. b[34..]];
        both[32] = 2;

        byte[] Render(byte[][] packets)
        {
            var decoder = new ProgressiveDecoder();
            var dst = Enumerable.Repeat((byte)88, 128 * 64 * 4).ToArray();
            foreach (var packet in packets)
            {
                var dirty = new Region16();
                Assert.IsTrue(decoder.TryDecompress(1, 1, packet, dst, 512, false, 128, 64, 0, 0, dirty));
                if (packet == both)
                {
                    Assert.IsTrue(dirty.Rectangles.ToArray().Any(r => r.Left == 0));
                    Assert.IsTrue(dirty.Rectangles.ToArray().Any(r => r.Right == start + 16));
                }
            }
            return dst;
        }
        var result = Render([both]);
        CollectionAssert.AreEqual(Render([a, b]), result);
        Assert.AreNotEqual((byte)88, result[0]);
        Assert.AreEqual((byte)88, result[60 * 4]);
    }
}

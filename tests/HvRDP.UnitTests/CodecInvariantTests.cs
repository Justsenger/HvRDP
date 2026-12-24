using System.Buffers.Binary;
using HvRDP.Channels;
using HvRDP.Codecs;
using HvRDP.Graphics.D3D11;
using HvRDP.Memory;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace HvRDP.UnitTests;

[TestClass]
public sealed class CodecInvariantTests
{
    [TestMethod]
    public void PlanarCoSignComesFromPacketEvenWhenDiscardingAlpha()
    {
        foreach (bool alpha in new[] { true, false })
        foreach (bool keep in new[] { true, false })
        foreach (bool subsample in new[] { true, false })
        {
            const int width = 10, height = 2;
            int chroma = subsample ? 5 : 20;
            List<byte> wire = [(byte)((alpha ? 0 : 32) | (subsample ? 8 : 0) | 1)];
            if (alpha) wire.AddRange(Enumerable.Repeat((byte)47, 20));
            wire.AddRange(Enumerable.Repeat((byte)100, 20));
            wire.AddRange(Enumerable.Repeat((byte)20, chroma));
            wire.AddRange(new byte[chroma]);
            byte[] pixels = new byte[80];
            Assert.IsTrue(new PlanarDecoder().TryDecompress(wire.ToArray(), width, height, pixels,
                40, 0, 0, width, height, keep, false));
            for (int x = 0; x < 20; x++)
            {
                Assert.AreEqual((byte)(alpha ? 80 : 120), pixels[x * 4]);
                Assert.AreEqual((byte)(alpha ? 120 : 80), pixels[x * 4 + 2]);
                Assert.AreEqual((byte)(keep && alpha ? 47 : 255), pixels[x * 4 + 3]);
            }
        }
    }

    [TestMethod]
    public void BitmapGreenAndPredictorAcrossFirstScanline()
    {
        var decoder = new RleBitmapDecoder();
        byte[] pixel = new byte[4];
        for (int green = 0; green < 64; green++)
        {
            int packed = green << 5;
            Assert.IsTrue(decoder.TryDecompressToBgra32([0x61, (byte)packed, (byte)(packed >> 8)],
                1, 1, 16, pixel, 4, 0, 0, 1, 1));
            Assert.AreEqual((byte)((green << 2) | (green >> 4)), pixel[1]);
        }
        foreach (byte[] packet in new byte[][] { [0x28], [0x41, 0xff], [0x61, 3, 5, 9, 7] })
        {
            var dst = new byte[32];
            Assert.IsTrue(decoder.TryDecompressToBgra32(packet, 4, 2, 24, dst, 16, 0, 0, 4, 2, false));
            Assert.AreEqual((byte)(packet[0] == 0x61 ? 3 : 255), dst[0]);
            Assert.AreEqual((byte)(packet[0] == 0x61 ? 3 : 0), dst[16]);
        }
    }

    [TestMethod]
    public void UnequalBandsDoNotCoalesceOnlyTheirRightSuffix()
    {
        Region16 region = new();
        region.UnionRect(new(0, 0, 4, 5));
        region.UnionRect(new(8, 0, 12, 5));
        region.UnionRect(new(8, 5, 12, 10));
        Assert.AreEqual(3, region.Rectangles.Length);
        Assert.AreEqual(5, region.Rectangles[1].Bottom);
        region.UnionRect(new(0, 5, 4, 10));
        Assert.AreEqual(2, region.Rectangles.Length);
        Assert.AreEqual(10, region.Rectangles[0].Bottom);
    }

    [TestMethod]
    public void LargeRawZgfxSingleSegmentPreservesEveryByte()
    {
        var decoder = new ZgfxDecompressor();
        byte[] raw = new byte[131075];
        new Random(431).NextBytes(raw);
        raw[0] = 0xe0;
        raw[1] = 0;
        Assert.IsTrue(decoder.TryDecompress(raw, out var result));
        Assert.IsTrue(result.SequenceEqual(raw.AsSpan(2)));
    }

    [TestMethod]
    public void ClearRollbackAndEdgeClippingPreserveAlphaAndCache()
    {
        var decoder = new ClearCodecDecoder();
        var dst = Enumerable.Repeat((byte)33, 24).ToArray();
        bool Decode(byte[] p) => decoder.TryDecompress(p, 2, 7, dst, 4, true, 0, 0, 1, 6);
        byte[] initial = ClearCodecResetTests.Band(0, 2);
        initial[18] = 1;
        initial[20] = 6;
        Assert.IsTrue(Decode(initial));
        Assert.AreEqual((byte)33, dst[0]);
        Assert.AreEqual((byte)50, dst[4]);
        Assert.AreEqual((byte)33, dst[7]);
        var bad = ClearCodecResetTests.Band(1, 1);
        bad[0] = 4;
        bad[27] = 210;
        bad[10] = 1;
        Assert.IsFalse(Decode([.. bad, 0]));
        Assert.IsTrue(Decode(ClearCodecResetTests.Band(1, 1, 0)));
        Assert.AreEqual((byte)50, dst[0]);
        Assert.AreEqual((byte)33, dst[3]);
    }

    [TestMethod]
    public void ClearConfirmedZeroAtWrapResetsGlyphCache()
    {
        var decoder = new ClearCodecDecoder();
        byte[] pixels = new byte[4];
        bool Decode(byte[] packet) => decoder.TryDecompress(packet, 1, 1, pixels, 4, true, 0, 0, 1, 1);
        Assert.IsTrue(Decode([1,255,1,0,4,0,0,0,0,0,0,0,0,0,0,0,20,21,22,1]));
        decoder.OnQualityConfirmed();
        Assert.IsFalse(Decode([3,0,1,0]));
        Assert.IsTrue(Decode([0,0,4,0,0,0,0,0,0,0,0,0,0,0,3,4,5,1]));
        Assert.IsFalse(Decode([3,1,1,0]));
    }

    [TestMethod]
    public void ProgressiveDeltaUsesLastCommittedSurfaceTileAcrossContexts()
    {
        var codec = new ProgressiveDecoder();
        var region = new Region16();
        var pixels = new byte[64 * 64 * 4];
        static byte[] Tile(byte gray) => ProgressiveDecoder.EncodeSimpleFrameForTest(
            Enumerable.Repeat(gray, 64 * 64 * 4).ToArray(), [new(0, 0, 64, 64)]);
        bool Decode(ushort surface, uint context, byte[] packet) =>
            codec.TryDecompress(surface, context, packet, pixels, 256, false, 64, 64, 0, 0, region, context);

        var unchanged = Tile(128);
        // The test encoder emits one region, one rectangle and one quant entry.
        const int tileStart = 12 + 10 + 12 + 18 + 8 + 5;
        Assert.AreEqual(0xCCC5, (int)BinaryPrimitives.ReadUInt16LittleEndian(unchanged.AsSpan(tileStart)));
        unchanged[tileStart + 13] = 1;
        Assert.IsTrue(Decode(3, 1, Tile(49)));
        var first = pixels.ToArray();
        Assert.IsTrue(Decode(3, 2, unchanged));
        CollectionAssert.AreEqual(first, pixels);
        Assert.AreEqual(2, codec.ContextCount);
        Assert.IsTrue(Decode(3, 2, Tile(202)));
        var second = pixels.ToArray();
        Assert.IsFalse(Decode(3, 1, [.. Tile(71), 1]));
        Assert.IsTrue(Decode(3, 1, unchanged));
        CollectionAssert.AreEqual(second, pixels);
        codec.DeleteEncodingContext(3, 1);
        codec.DeleteEncodingContext(3, 2);
        Assert.AreEqual(0, codec.ContextCount);
        Assert.IsTrue(Decode(3, 7, unchanged));
        CollectionAssert.AreEqual(second, pixels);
        Assert.IsTrue(Decode(4, 1, unchanged));
        Assert.AreEqual(128, (int)pixels[0]);
        codec.DeleteSurfaceContext(3);
        Assert.IsTrue(Decode(3, 3, unchanged));
        Assert.AreEqual(128, (int)pixels[0]);
        Assert.IsTrue(Decode(3, 3, Tile(77)));
        codec.Reset();
        Assert.IsTrue(Decode(3, 4, unchanged));
        Assert.AreEqual(128, (int)pixels[0]);
    }

    [TestMethod]
    public void IndependentProgressiveContextsRollbackAndClip()
    {
        var codec = new ProgressiveDecoder();
        var dirty = new Region16();
        var pixels = new byte[32 * 32 * 4];
        byte[] frame = ProgressiveDecoder.EncodeSimpleFrameForTest(new byte[16384], [new(0,0,64,64)]);
        bool Decode(uint id, byte[] stream) => codec.TryDecompress(3, 1, stream, pixels, 128,
            false, 32, 32, 0, 0, dirty, id);
        Assert.IsTrue(Decode(12, frame));
        Assert.AreEqual(32, dirty.Extents.Right);
        Assert.AreEqual(32, dirty.Extents.Bottom);
        Assert.IsTrue(Decode(13, frame));
        Assert.AreEqual(2, codec.ContextCount);
        codec.DeleteEncodingContext(3, 12);
        Assert.AreEqual(1, codec.ContextCount);
        byte[] invalid = [.. frame, 1];
        Array.Fill(pixels, (byte)81);
        Assert.IsFalse(Decode(13, invalid));
        Assert.IsTrue(pixels.All(x => x == 81));
        byte[] eight = [.. frame[..65], .. Enumerable.Repeat((byte)0x66, 35), .. frame[65..]];
        eight[43] = 8;
        BinaryPrimitives.WriteInt32LittleEndian(eight.AsSpan(36), BinaryPrimitives.ReadInt32LittleEndian(frame.AsSpan(36)) + 35);
        Assert.IsTrue(Decode(13, eight));
        eight[43] = 9;
        Assert.IsFalse(Decode(13, eight));
        codec.DeleteSurfaceContext(3);
        Assert.AreEqual(0, codec.ContextCount);
    }

    [TestMethod]
    public void ClassicRemoteFxRequiresCompleteFramesAndBlitsEveryRegion()
    {
        static byte[] Block(ushort kind, byte[] data)
        {
            byte[] block = [0,0,0,0,0,0,.. data];
            BinaryPrimitives.WriteUInt16LittleEndian(block, kind);
            BinaryPrimitives.WriteInt32LittleEndian(block.AsSpan(2), block.Length);
            return block;
        }
        byte[] headers = [.. Block(0xccc0, [0xca,0xac,0xcc,0xca,0,1]), .. Block(0xccc1, [1,1,0,1]),
            .. Block(0xccc2, [1,0,128,0,64,0]), .. Block(0xccc3, [1,255,0,64,0,0,2])];
        byte[] zero = ProgressiveDecoder.EncodeRlgr1Simple(new short[4096]);
        byte lo = (byte)zero.Length, hi = (byte)(zero.Length >> 8);
        byte[] Frame(byte x)
        {
            byte[] tile = Block(0xcac3, [0,0,0,x,0,0,0,lo,hi,lo,hi,lo,hi,.. zero,.. zero,.. zero]);
            byte[] set = [1,0,0xc2,0xca,0,0,0,0,1,64,1,0,0,0,0,0,0x66,0x66,0x66,0x66,0x66,.. tile];
            BinaryPrimitives.WriteInt32LittleEndian(set.AsSpan(12), tile.Length);
            return [.. Block(0xccc4, [1,0,0,0,0,0,1,0]), .. Block(0xccc6, [1,0,0,0,0]),
                .. Block(0xccc7, set), .. Block(0xccc5, [1,0])];
        }
        byte[] dst = Enumerable.Repeat((byte)23, 128 * 64 * 4).ToArray();
        var codec = new RemoteFxDecoder();
        bool Decode(byte[] data) => codec.TryDecode(data, dst, 512, true, 128, 64, 0, 0, new());
        Assert.IsFalse(Decode([.. headers, .. Frame(0)[..^8]]));
        Assert.IsTrue(Decode([.. headers, .. Frame(0), .. Frame(1)]));
        Assert.AreNotEqual((byte)23, dst[0]);
        Assert.AreEqual(dst[0], dst[256]);
        Assert.AreEqual((byte)23, dst[3]);
        for (int n = 1; n <= 6; n++) Assert.IsFalse(Decode([.. Frame(0), .. new byte[n]]));
        Assert.IsTrue(Decode(Frame(1)));
    }
}

using System.Buffers.Binary;
using HvRDP.Channels;
using HvRDP.Codecs;
using HvRDP.Graphics.D3D11;
using HvRDP.Memory;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace HvRDP.UnitTests;

[TestClass]
public sealed class ClearCodecResetTests
{
    // Six-pixel columns with synthetic colors. Reproduce the slot numbers seen
    // immediately after a graphics reset on the two cursor paths.
    internal static byte[] Band(byte sequence, int columns, int repeat = -1, bool shortHit = false)
    {
        int literalCount = repeat < 0 ? columns : columns - 1;
        int length = 11 + literalCount * 20 + (repeat < 0 ? 0 : shortHit ? 3 : 2);
        byte[] packet = new byte[14 + length];
        packet[1] = sequence;
        BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(6), length);
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(16), (ushort)(columns - 1));
        packet[20] = 5;
        int pos = 25;
        for (int x = 0; x < literalCount; x++)
        {
            packet[pos + 1] = 6;
            pos += 2;
            for (int y = 0; y < 6; y++)
            {
                packet[pos++] = (byte)(50 + y);
                packet[pos++] = 100;
                packet[pos++] = 150;
            }
        }
        if (repeat >= 0)
            BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(pos), (ushort)((shortHit ? 0x4000 : 0x8000) | repeat));
        return packet;
    }

    private static byte[] Decode(GfxSoftwareCodecProvider provider, byte[] packet, int columns)
    {
        var pixels = new byte[24 * columns];
        Assert.IsTrue(provider.TryDecodeClearCodec(packet, columns, 6, pixels, columns * 4,
            GfxSurfacePixelFormat.Xrgb8888, 0, 0, columns, 6));
        return pixels;
    }

    [TestMethod]
    [DataRow(150, 7)]
    [DataRow(244, 9)]
    public void ResetGraphicsKeepsNextColumnIndex(int priorColumns, int sequence)
    {
        var codecs = new GfxSoftwareCodecProvider();
        using var compositor = new FrameCompositor();
        using var pipeline = new GfxSurfacePipeline(compositor, () => { }, _ => { }, softwareCodecs: codecs);
        Assert.IsTrue(pipeline.ResetGraphics(1024, 768, 1));
        Decode(codecs, Band((byte)(sequence - 1), priorColumns), priorColumns);
        Assert.IsTrue(pipeline.ResetGraphics(1024, 768, 2));
        var output = Decode(codecs, Band((byte)sequence, 2, priorColumns), 2);
        for (int y = 0; y < 6; y++)
        {
            Assert.AreEqual((byte)(50 + y), output[y * 8]);
            Assert.IsTrue(output.AsSpan(y * 8, 4).SequenceEqual(output.AsSpan(y * 8 + 4, 4)));
        }
    }

    [TestMethod]
    public void SurfaceResizePreservesShortColumnsAndReconnectRestartsCache()
    {
        var codecs = new GfxSoftwareCodecProvider();
        using var compositor = new FrameCompositor();
        using var pipeline = new GfxSurfacePipeline(compositor, () => { }, _ => { }, softwareCodecs: codecs);
        Assert.IsTrue(pipeline.ResetGraphics(1024, 768, 1));
        byte[] expected = Decode(codecs, Band(0, 1), 1);
        Assert.IsTrue(pipeline.ResetGraphics(1280, 800, 2));
        CollectionAssert.AreEqual(expected, Decode(codecs, Band(1, 1, 0, shortHit: true), 1));
        pipeline.ResetConnection();
        Assert.IsTrue(pipeline.ResetGraphics(1024, 768, 3));
        var output = Decode(codecs, Band(0, 2, 0), 2);
        Assert.IsTrue(expected.AsSpan(0, 4).SequenceEqual(output.AsSpan(4, 4)));
    }
}

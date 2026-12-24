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
    [TestMethod]
    [DataRow(true, false)]
    [DataRow(true, true)]
    [DataRow(false, false)]
    [DataRow(false, true)]
    public void ConfirmedSwitchAcceptsClearRestartOrContinuityOnce(bool restart, bool shortHit)
    {
        using var provider = new GfxSoftwareCodecProvider();
        using var compositor = new FrameCompositor();
        using var pipeline = new GfxSurfacePipeline(compositor, () => { }, _ => { },
            softwareCodecs: provider, forceSoftwareRendering: true);
        var gfx = new RdpgfxChannel(pipeline, HvRdpQualityMode.Balanced, _ => { });
        var channel = gfx.AcceptChannel(1, _ => { })!;
        channel.OnOpen();
        void Send(ushort command, byte[] body)
        {
            byte[] packet = new byte[10 + body.Length];
            packet[0] = 0xe0;
            BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(2), command);
            BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(6), body.Length + 8);
            body.CopyTo(packet, 10);
            channel.OnDataReceived(packet);
        }
        byte[] caps = new byte[12];
        BinaryPrimitives.WriteUInt32LittleEndian(caps, RdpgfxCapVersions.V115);
        caps[4] = 4;
        caps[8] = (byte)RdpgfxCapsFlags.AvcDisabled;
        Send(0x13, caps);
        Send(11, new byte[8]);
        Send(12, new byte[4]);
        byte[] previous = Decode(provider, Band(0, 1), 1);
        Assert.IsTrue(gfx.RequestQuality(HvRdpQualityMode.Quality));
        bool Accepts(byte seq) => provider.TryDecodeClearCodec(Band(seq, 1), 1, 6, new byte[24], 4,
            GfxSurfacePixelFormat.Xrgb8888, 0, 0, 1, 6);
        Assert.IsFalse(Accepts(0), "An advertisement alone cannot restart the decoder");
        Send(0x13, caps);
        if (restart)
        {
            var packet = Band(0, 1);
            packet[27] = 218;
            previous = Decode(provider, packet, 1);
            Assert.AreEqual((byte)218, previous[0]);
        }
        CollectionAssert.AreEqual(previous, Decode(provider, Band(1, 1, 0, shortHit), 1));
        if (!restart)
        {
            // The immediately preceding column hit came from the previous encoder.
            Assert.IsTrue(Accepts(0));
            Assert.IsTrue(Accepts(1));
        }
        Assert.IsFalse(Accepts(0), "Only one sequence restart per confirmation");
        Assert.IsTrue(Accepts(2));
        channel.OnClose();
    }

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

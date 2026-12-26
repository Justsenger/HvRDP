using System.Runtime.CompilerServices;
using HvRDP.Channels;
using HvRDP.Codecs;
using HvRDP.Graphics;
using HvRDP.Memory;
using static System.Buffers.Binary.BinaryPrimitives;

namespace HvRDP.Tests.MultiplexingGfx;

internal sealed class GraphicsRig : IDisposable
{
    internal FrameCompositor Compositor { get; } = new();
    internal GfxSurfacePipeline Pipeline { get; }
    internal SurfaceStore Store => GetStore(Pipeline);
    internal GfxSoftwareCodecProvider? Codecs { get; }
    internal RdpgfxChannel Owner { get; }
    internal RdpgfxChannel.ChannelInstance Channel { get; }
    internal List<byte[]> Sent { get; } = [];
    internal List<(uint Version, bool Confirm)> Updates { get; } = [];
    internal List<(int Width, int Height)> Resizes { get; } = [];
    internal uint CodecMask { get; private set; }

    internal GraphicsRig(bool codecs = false)
    {
        Codecs = codecs ? new GfxSoftwareCodecProvider() : null;
        Pipeline = new(Compositor, () => { }, mask => CodecMask |= mask,
            softwareCodecs: Codecs, forceSoftwareRendering: true);
        Owner = new(Pipeline, HvRdpQualityMode.FrameRate,
            (v, ok) => Updates.Add((v, ok)), (w, h) => Resizes.Add((w, h)));
        Channel = (RdpgfxChannel.ChannelInstance)Owner.AcceptChannel(7, p => Sent.Add(p.ToArray()))!;
        Channel.OnOpen();
        Assert.AreEqual((ushort)0x12, ReadUInt16LittleEndian(Sent.Single()));
        Sent.Clear();
    }

    // Use the real capability builder to exercise video negotiation without a hardware device.
    internal void OfferVideo(HvRdpQualityMode mode)
    {
        _ = RdpgfxChannel.BuildCapsAdvertisePdu(mode, true, true, out var offer);
        LastOffer(Channel) = offer;
    }

    internal void Receive(params byte[][] commands)
    {
        byte[] envelope = new byte[2 + commands.Sum(c => c.Length)];
        envelope[0] = ZgfxDecompressor.DescriptorSingle;
        int offset = 2;
        foreach (byte[] command in commands)
        {
            command.CopyTo(envelope, offset);
            offset += command.Length;
        }
        Channel.OnDataReceived(envelope);
    }

    internal void Confirm(uint version = RdpgfxCapVersions.V115, uint flags = RdpgfxCapsFlags.AvcDisabled)
    {
        Receive(GfxPdu.Confirmation(version, flags));
        Assert.AreEqual((version, true), Updates[^1]);
    }

    internal GfxSurface Create(ushort id, int width, int height)
    {
        Assert.IsTrue(Pipeline.CreateSurface(id, width, height, GfxSurfacePixelFormat.Xrgb8888));
        return Surface(id);
    }

    internal GfxSurface Surface(ushort id)
    {
        var surface = Store.FindSurfaceLocked(id);
        Assert.IsNotNull(surface);
        return surface;
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_store")]
    private static extern ref SurfaceStore GetStore(GfxSurfacePipeline pipeline);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_lastAdvertised")]
    private static extern ref List<RdpgfxChannel.AdvertisedCapSet> LastOffer(RdpgfxChannel.ChannelInstance channel);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_frameStartTickMs")]
    internal static extern ref ulong FrameStart(RdpgfxChannel.ChannelInstance channel);

    public void Dispose()
    {
        Channel.OnClose();
        Pipeline.Dispose();
        Compositor.Dispose();
    }
}

internal static class GfxPdu
{
    internal static byte[] Command(ushort id, byte[]? body = null)
    {
        var command = new byte[8 + (body?.Length ?? 0)];
        WriteUInt16LittleEndian(command, id);
        WriteInt32LittleEndian(command.AsSpan(4), command.Length);
        body?.CopyTo(command, 8);
        return command;
    }

    internal static byte[] Confirmation(uint version, uint flags)
    {
        var body = new byte[version == RdpgfxCapVersions.V101 ? 24 : 12];
        WriteUInt32LittleEndian(body, version);
        WriteInt32LittleEndian(body.AsSpan(4), body.Length - 8);
        WriteUInt32LittleEndian(body.AsSpan(8), flags);
        return Command(0x13, body);
    }

    internal static byte[] CreateSurface(ushort id, ushort width, ushort height)
    {
        byte[] body = new byte[7];
        WriteUInt16LittleEndian(body, id);
        WriteUInt16LittleEndian(body.AsSpan(2), width);
        WriteUInt16LittleEndian(body.AsSpan(4), height);
        body[6] = (byte)GfxSurfacePixelFormat.Xrgb8888;
        return Command(9, body);
    }

    internal static byte[] Start(uint frameId, uint timestamp = 0)
    {
        byte[] body = new byte[8];
        WriteUInt32LittleEndian(body, timestamp);
        WriteUInt32LittleEndian(body.AsSpan(4), frameId);
        return Command(0x0B, body);
    }

    internal static byte[] End(uint frameId)
    {
        byte[] body = new byte[4];
        WriteUInt32LittleEndian(body, frameId);
        return Command(0x0C, body);
    }

    internal static byte[] Reset(uint w = 64, uint h = 64, uint monitors = 1)
    {
        var body = new byte[332];
        WriteUInt32LittleEndian(body, w);
        WriteUInt32LittleEndian(body.AsSpan(4), h);
        WriteUInt32LittleEndian(body.AsSpan(8), monitors);
        WriteUInt32LittleEndian(body.AsSpan(20), w);
        WriteUInt32LittleEndian(body.AsSpan(24), h);
        body[28] = 1;
        return Command(0x0E, body);
    }

    internal static byte[] Wire(ushort codec, ushort width, ushort height, byte[] payload)
    {
        var body = new byte[17 + payload.Length];
        body[0] = 1;
        WriteUInt16LittleEndian(body.AsSpan(2), codec);
        body[4] = (byte)GfxSurfacePixelFormat.Xrgb8888;
        WriteUInt16LittleEndian(body.AsSpan(9), width);
        WriteUInt16LittleEndian(body.AsSpan(11), height);
        WriteInt32LittleEndian(body.AsSpan(13), payload.Length);
        payload.CopyTo(body, 17);
        return Command(1, body);
    }

    internal static byte[] Progressive(ushort id, uint context)
    {
        var pixels = Enumerable.Repeat((byte)173, 64 * 64 * 4).ToArray();
        byte[] encoded = ProgressiveTestEncoder.EncodeSimpleFrame(pixels, [new(0, 0, 64, 64)]);
        var body = new byte[13 + encoded.Length];
        WriteUInt16LittleEndian(body, id);
        WriteUInt16LittleEndian(body.AsSpan(2), RdpgfxCodecIds.CaProgressive);
        WriteUInt32LittleEndian(body.AsSpan(4), context);
        body[8] = (byte)GfxSurfacePixelFormat.Xrgb8888;
        WriteInt32LittleEndian(body.AsSpan(9), encoded.Length);
        encoded.CopyTo(body, 13);
        return Command(2, body);
    }

    internal static byte[] ScaledOutput(uint x, uint y, uint w, uint h)
    {
        byte[] body = new byte[20];
        body[0] = 1;
        WriteUInt32LittleEndian(body.AsSpan(4), x);
        WriteUInt32LittleEndian(body.AsSpan(8), y);
        WriteUInt32LittleEndian(body.AsSpan(12), w);
        WriteUInt32LittleEndian(body.AsSpan(16), h);
        return Command(0x17, body);
    }

    internal static byte[] Window(ushort surface, ulong window, uint w, uint h,
        (uint Width, uint Height)? target = null)
    {
        byte[] body = new byte[target.HasValue ? 26 : 18];
        WriteUInt16LittleEndian(body, surface);
        WriteUInt64LittleEndian(body.AsSpan(2), window);
        WriteUInt32LittleEndian(body.AsSpan(10), w);
        WriteUInt32LittleEndian(body.AsSpan(14), h);
        if (target is { } scale)
        {
            WriteUInt32LittleEndian(body.AsSpan(18), scale.Width);
            WriteUInt32LittleEndian(body.AsSpan(22), scale.Height);
        }
        return Command((ushort)(target.HasValue ? 0x18 : 0x15), body);
    }
}

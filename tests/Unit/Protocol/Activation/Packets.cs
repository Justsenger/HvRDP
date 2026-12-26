using System.Buffers.Binary;
using HvRDP.Protocol;
using HvRDP.Security;
using HvRDP.Transport;

namespace HvRDP.Tests.ProtocolActivation;

// Small in-memory fixtures. Construct the lengths independently of the readers under test.
internal static class Packets
{
    internal const ushort User = 1007, Io = 1003, Message = 1008;
    internal const uint Share = 0x103EA;
    internal static byte[] Le16(int value) => [(byte)value, (byte)(checked((ushort)value) >> 8)];
    internal static byte[] Be16(int value) => [(byte)(checked((ushort)value) >> 8), (byte)value];
    internal static byte[] Le32(uint value) => [(byte)value, (byte)(value >> 8), (byte)(value >> 16), (byte)(value >> 24)];
    internal static ushort Word(ReadOnlySpan<byte> bytes, int offset = 0)
        => BinaryPrimitives.ReadUInt16LittleEndian(bytes[offset..]);
    internal static uint Dword(ReadOnlySpan<byte> bytes, int offset = 0)
        => BinaryPrimitives.ReadUInt32LittleEndian(bytes[offset..]);
    internal static ushort NetworkWord(ReadOnlySpan<byte> bytes, int offset)
        => BinaryPrimitives.ReadUInt16BigEndian(bytes[offset..]);

    internal static byte[] PerSize(int length) => length < 128 ? [(byte)length] : Be16(length | 0x8000);
    internal static byte[] Tpkt(byte[] mcs) => [3, 0, .. Be16(7 + mcs.Length), 2, 0xF0, 0x80, .. mcs];

    internal static byte[] Indication(byte[] body, ushort channel = Io)
        => Tpkt([0x68, 0, 6, .. Be16(channel), 0x70, .. PerSize(body.Length), .. body]);

    internal static byte[] Disconnect(int reason = 0)
        => Tpkt([(byte)(0x20 | (reason >> 1)), (byte)((reason & 1) << 7)]);

    internal static byte[] Header(ushort flags, byte[] body, ushort high = 0)
        => [.. Le16(flags), .. Le16(high), .. body];

    internal static byte[] Block(int type, byte[] body) => [.. Le16(type), .. Le16(4 + body.Length), .. body];

    internal static byte[] Bitmap(int width, int height)
        => Block(2, [32, 0, 1, 0, 1, 0, 1, 0, .. Le16(width), .. Le16(height), .. new byte[12]]);

    internal static byte[] Input(int flags) => Block(13, [.. Le16(flags), .. new byte[82]]);

    internal static byte[] DemandWith(uint share, params byte[][] caps)
    {
        byte[] area = [.. Le16(caps.Length), 0, 0, .. caps.SelectMany(cap => cap)];
        return [.. Le16(22 + area.Length), 0x11, 0, 0xEA, 3, .. Le32(share),
            4, 0, .. Le16(area.Length), .. "RDP\0"u8, .. area, 0, 0, 0, 0];
    }

    internal static byte[] Demand(uint share = Share, int flags = 0x1BD, int width = 1280, int height = 720)
        => DemandWith(share, Block(1, new byte[20]), Bitmap(width, height), Input(flags));

    internal static byte[] Deactivate() => [6, 0, 0x16, 0, 0xEA, 3];

    internal static byte[] Data(byte kind, byte[] body, uint share = Share)
        => [.. Le16(18 + body.Length), 0x17, 0, 0xEA, 3, .. Le32(share),
            0, 1, .. Le16(4 + body.Length), kind, 0, 0, 0, .. body];

    internal static StandardRdpSecurity StandardLayer(bool server)
        => new(StandardRdpSecurity.EncryptionMethod128Bit, StandardRdpSecurity.EncryptionLevelHigh,
            Enumerable.Repeat((byte)0x33, 32).ToArray(), Enumerable.Repeat((byte)0x77, 32).ToArray(),
            isServerSide: server);

    internal static List<byte[]> Frames(MemoryStream output)
    {
        var result = new List<byte[]>();
        ReadOnlySpan<byte> remaining = output.ToArray();
        while (!remaining.IsEmpty)
        {
            Assert.IsTrue(remaining.Length >= 4 && remaining[0] == 3);
            int length = NetworkWord(remaining, 2);
            Assert.IsTrue(length >= 4 && length <= remaining.Length);
            result.Add(remaining[..length].ToArray());
            remaining = remaining[length..];
        }
        return result;
    }

    internal static byte[] SentBody(byte[] frame, ushort channel = Io)
    {
        Assert.AreEqual("02F080640006", Convert.ToHexString(frame.AsSpan(4, 6)));
        Assert.AreEqual(channel, NetworkWord(frame, 10));
        int offset = frame[13] < 128 ? 14 : 15;
        int length = offset == 14 ? frame[13] : NetworkWord(frame, 13) & 0x3FFF;
        Assert.AreEqual(length, frame.Length - offset);
        return frame[offset..];
    }

    internal static Dictionary<ushort, byte[]> Blocks(ReadOnlySpan<byte> bytes)
    {
        var result = new Dictionary<ushort, byte[]>();
        while (!bytes.IsEmpty)
        {
            Assert.IsTrue(bytes.Length >= 4);
            int size = Word(bytes, 2);
            Assert.IsTrue(size >= 4 && size <= bytes.Length);
            result.Add(Word(bytes), bytes[..size].ToArray());
            bytes = bytes[size..];
        }
        return result;
    }

    internal static Dictionary<ushort, byte[]> ConfirmCaps(byte[] confirm)
    {
        Assert.AreEqual((ushort)confirm.Length, Word(confirm));
        Assert.AreEqual((ushort)0x13, Word(confirm, 2));
        Assert.AreEqual(User, Word(confirm, 4));
        int offset = 16 + Word(confirm, 12);
        Assert.AreEqual(confirm.Length - offset, (int)Word(confirm, 14));
        var caps = Blocks(confirm.AsSpan(offset + 4));
        Assert.HasCount(Word(confirm, offset), caps);
        return caps;
    }

    internal static HvRdpSessionOptions Options(bool enhanced = true) => new()
    {
        VmId = Guid.NewGuid(),
        EnhancedMode = enhanced,
        ForceSoftwareRendering = true,
        RedirectClipboard = false,
        RedirectAudioInput = false,
        RedirectAudioOutput = false
    };
}

internal sealed class MemoryConnection : IFastPathUpdateSink, IAsyncDisposable
{
    private readonly MemoryStream _input;
    internal MemoryStream Output { get; }
    internal HvRdpSession Session { get; }
    internal ConnectionRun Run => Session.Runtime.Run;
    internal InboundRouter Router { get; }
    internal List<(uint Share, int Flags)> Resets { get; } = [];

    internal MemoryConnection(byte[] input, bool enhanced = true, ushort message = 0, bool handshake = false,
        MemoryStream? output = null)
    {
        Output = output ?? new MemoryStream();
        Session = new(Packets.Options(enhanced));
        _input = new(input, writable: false);
        Run.Open((_input, Output));
        if (!handshake)
        {
            Run.UserId = Packets.User;
            Run.IoId = Packets.Io;
            Run.MessageId = message;
            Run.ShareId = Packets.Share;
        }
        Router = Session.Runtime.CreateRouter();
    }

    internal Task<HvRdpConnectedInfo> Handshake()
        => RdpHandshake.ActivateAsync(Run, Router, this, connectVmms: false, CancellationToken.None);

    public void ResetFrame() => Resets.Add((Run.ShareId, Volatile.Read(ref Run.InputFlags)));
    public void OnPointerHidden() => Assert.Fail();
    public void OnPointerDefault() => Assert.Fail();
    public void OnPointerPosition(int x, int y) => Assert.Fail();
    public void OnPointerShape(DecodedPointerImage image) => Assert.Fail();
    public void OnSurfaceFrameMarker(bool isBegin, uint frameId) => Assert.Fail();
    public void OnSurfaceBits(in SurfaceBitsCommand command) => Assert.Fail();
    public void OnLegacyBitmapUpdate(ReadOnlySpan<LegacyBitmapRectUpdate> rectangles) => Assert.Fail();

    public async ValueTask DisposeAsync()
    {
        try { await Session.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)); }
        finally
        {
            _input.Dispose();
            Output.Dispose();
        }
    }
}

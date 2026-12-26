using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Text;
using System.Threading.Channels;
using HvRDP.Channels;
using HvRDP.Graphics;
using HvRDP.Protocol;
using static HvRDP.Tests.AudioAndLifecycle.AudioFixture;
using static HvRDP.Channels.CliprdrChannel;

namespace HvRDP.Tests.AudioAndLifecycle;

// Reuse the packet shapes in AutoDetectAndEdgeCaseTests.Packets and GraphicsReconnect.
// Each connection has its own byte stream, channel bindings and activation exchange.
internal sealed class OfflinePeer : Stream
{
    private const ushort User = 1007, Io = 1003, Dvc = 1004, Clip = 1005, Sound = 1008;
    private const uint Share = 0x103ea;
    private const int Width = 320, Height = 240;
    private readonly Channel<byte[]> _input = Channel.CreateUnbounded<byte[]>();
    private ReadOnlyMemory<byte> _current;
    private uint _frameId;

    internal void Activate()
    {
        Enqueue([3,0,0,19, 14,0xd0,0,0,0x12,0x34,0, 2,15,8,0, 2,0,0,0]);
        byte[] blocks = [
            1,12,16,0, 4,0,8,0, 2,0,0,0, 8,0,0,0,
            3,12,16,0, .. Word(Io), 4,0, .. Word(Dvc), .. Word(Clip), .. Word(1006), .. Word(Sound)
        ];
        byte[] gcc = [0,5,0,20,124,0,1, 46, 20,0,1,1,1, 0,1,0xc0,0, .. "McDn"u8, (byte)blocks.Length, .. blocks];
        byte[] response = [10,1,0, 2,1,1, 48,24, 2,1,34, 2,1,2, 2,1,0, 2,1,1, 2,1,0, 2,1,1, 2,1,127, 2,1,2,
            4,(byte)gcc.Length, .. gcc];
        Enqueue(TpktFastPathFramer.WrapX224DataTpkt([0x7f,102,(byte)response.Length, .. response]));
        Enqueue(TpktFastPathFramer.WrapX224DataTpkt([0x2e,0,0,6]));
        Indication(Io, [.. Word(RdpActivationAndPdu.SecLicensePkt), 0,0, 0xff,3,16,0, 7,0,0,0, .. new byte[8]]);

        byte[] caps = [
            3,0,0,0, 1,0,24,0, .. new byte[20],
            2,0,28,0, 32,0, .. new byte[6], .. Word(Width), .. Word(Height), .. new byte[12],
            13,0,88,0, .. Word(0x01BD), .. new byte[82]
        ];
        Indication(Io, [.. Word(22 + caps.Length), 17,0,0xea,3, .. Dword(Share),
            4,0, .. Word(caps.Length), .. "RDP\0"u8, .. caps, 0,0,0,0]);
    }

    internal void Login() => Indication(Io,
        [22,0, 0x17,0, 0xea,3, .. Dword(Share), 0,1, 8,0, 0x26,0,0,0, 0,0,0,0]);

    private void Indication(ushort id, byte[] payload)
    {
        var data = McsSession.BuildSendDataRequestTpkt(User, id, payload);
        data[7] = (byte)((byte)McsDomainPduType.SendDataIndication << 2);
        Enqueue(data);
    }

    private void Send(ushort channel, byte[] pdu)
    {
        for (int offset = 0; offset < pdu.Length; offset += StaticChannelMux.ChannelChunkLength)
            Indication(channel, StaticChannelMux.MakeChunk(pdu, offset, false));
    }

    private void Create(byte id, string name) => Send(Dvc, [0x10, id, .. Encoding.ASCII.GetBytes(name), 0]);
    private void Data(byte id, byte[] data) => Send(Dvc, [0x30, id, .. data]);

    internal void OpenInput(byte id = 3, uint index = 0)
    {
        Create(id, AudinChannel.DvcChannelName);
        Data(id, CaptureOffer(Format(), Float()));
        Data(id, Open(index));
    }

    internal void CloseInput(byte id) => Send(Dvc, [0x40, id]);
    internal void OpenOutput() => Send(Sound, PlaybackOffer(Format()));
    internal void Audio(byte n) => Send(Sound, Wave([n, 0], n, n, n));

    internal void OpenClipboard()
    {
        uint flags = CbUseLongFormatNames | CbStreamFileClipEnabled | CbFileClipNoFilePaths | CbCanLockClipData;
        Send(Clip, BuildPacket(CbClipCaps, 0, [1,0,0,0, .. Word(CbCapsTypeGeneral), 12,0,
            .. Dword(CbCapsVersion2), .. Dword(flags)]));
        Send(Clip, BuildPacket(CbMonitorReady, 0, []));
    }

    internal void Text(string value)
    {
        Send(Clip, BuildPacket(CbFormatList, 0, [.. Dword(CfUnicodeText), 0,0]));
        Send(Clip, BuildPacket(CbFormatDataResponse, CbResponseOk, Encoding.Unicode.GetBytes(value + "\0")));
    }

    internal void Files()
    {
        Send(Clip, BuildPacket(CbFormatList, 0, [.. Dword(0xC055), .. Encoding.Unicode.GetBytes("FileGroupDescriptorW\0"),
            .. Dword(0xC056), .. Encoding.Unicode.GetBytes("FileContents\0")]));
        var descriptor = SerializeFileGroupDescriptorW([new("test.pcm", false, 42, null, 0)]);
        Send(Clip, BuildPacket(CbFormatDataResponse, CbResponseOk, descriptor));
    }

    internal void AcceptFiles() => Send(Clip, BuildPacket(CbFormatListResponse, CbResponseOk, []));

    internal void RequestFileBlock() => Send(Clip, BuildPacket(CbFileContentsRequest, 0,
        [.. Dword(77), .. Dword(0), .. Dword(FileContentsRange), .. Dword(2), .. Dword(0), .. Dword(4)]));

    internal void OpenDisplay()
    {
        Create(2, DispChannel.DvcChannelName);
        Data(2, [5,0,0,0, 20,0,0,0, 1,0,0,0, 0,32,0,0, 0,32,0,0]);
    }

    private void Graphics(byte code, byte[] body) =>
        Data(1, [0xe0,0, code,0,0,0, .. Dword((uint)(8 + body.Length)), .. body]);

    internal void OpenGraphics(bool localScale = false)
    {
        Create(1, RdpgfxChannel.DvcChannelName);
        uint version = localScale ? RdpgfxCapVersions.V81 : RdpgfxCapVersions.V100;
        uint flags = localScale ? RdpgfxCapsFlags.SmallCache : RdpgfxCapsFlags.AvcDisabled;
        Graphics(19, [.. Dword(version), 4,0,0,0, .. Dword(flags)]);
        Graphics(14, [.. Dword(Width), .. Dword(Height), 1, .. new byte[323]]);
        Graphics(9, [1,0, .. Word(Width), .. Word(Height), 0x20]);
        Graphics(15, [1,0,0,0, .. new byte[8]]);
    }

    internal void Frame(byte blue)
    {
        byte[] id = Dword(++_frameId);
        Graphics(11, [0,0,0,0, .. id]);
        Graphics(4, [1,0,blue,50,60,255,1,0, 0,0,0,0, .. Word(Width), .. Word(Height)]);
        Graphics(12, id);
    }

    private void Enqueue(byte[] data)
    {
        if (!_input.Writer.TryWrite(data)) throw new InvalidOperationException("Peer already completed");
    }

    internal void End() => _input.Writer.TryComplete();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        while (_current.IsEmpty)
        {
            if (!await _input.Reader.WaitToReadAsync(cancellationToken).AsTask().WaitAsync(TimeSpan.FromSeconds(8)))
                return 0;
            if (_input.Reader.TryRead(out var chunk)) _current = chunk;
        }

        int length = Math.Min(buffer.Length, _current.Length);
        _current[..length].CopyTo(buffer);
        _current = _current[length..];
        return length;
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}

// Capture actual transport writes, including messages already queued when a channel closes.
internal sealed class WireSink : MemoryStream
{
    internal readonly ConcurrentQueue<byte[]> DynamicData = new();
    internal readonly TaskCompletionSource<byte[]> FileReply = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _inputs, _waveConfirms, _clipLists;
    internal int Inputs => Volatile.Read(ref _inputs);
    internal int WaveConfirms => Volatile.Read(ref _waveConfirms);
    internal int ClipLists => Volatile.Read(ref _clipLists);
    internal Func<byte[], Task>? OnDynamic { get; set; }

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var frame = buffer.Span;
        if (frame[0] != 3)
        {
            Interlocked.Increment(ref _inputs);
            return ValueTask.CompletedTask;
        }
        if (frame.Length < 15 || frame[7] >> 2 != (int)McsDomainPduType.SendDataRequest) return ValueTask.CompletedTask;
        ushort channel = BinaryPrimitives.ReadUInt16BigEndian(frame[10..]);
        ReadOnlySpan<byte> bytes = frame[13..];
        if (!BerPerCodec.TryReadPerLength(ref bytes, out ushort length) || length < 9) return ValueTask.CompletedTask;
        var pdu = bytes[8..length];
        if (channel == 1004 && pdu[0] is 0x24 or 0x28 or 0x30 or 0x40)
        {
            byte[] packet = pdu.ToArray();
            DynamicData.Enqueue(packet);
            if (OnDynamic is { } hook) return new(hook(packet).WaitAsync(TimeSpan.FromSeconds(8)));
        }
        if (channel == 1008 && pdu[0] == RdpsndChannel.SndcWaveConfirm) Interlocked.Increment(ref _waveConfirms);
        if (channel == 1005 && pdu[0] == CbFormatList && pdu.Length > 8) Interlocked.Increment(ref _clipLists);
        if (channel == 1005 && pdu[0] == CbFileContentsResponse) FileReply.TrySetResult(pdu.ToArray());
        return ValueTask.CompletedTask;
    }
}

internal sealed class OfflineSession : IAsyncDisposable
{
    internal static HvRdpSessionOptions Options => new()
    {
        VmId = Guid.NewGuid(), EnhancedMode = true, Width = 320, Height = 240,
        RedirectFileClipboard = true, ForceSoftwareRendering = true, ForceDisableH264 = true, ForceDisableHevc = true
    };
    internal readonly HvRdpSession Session;
    internal readonly OfflinePeer Peer = new();
    internal readonly WireSink Writes = new();
    internal readonly TaskCompletionSource<HvRdpDisconnectInfo> Done = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal readonly TaskCompletionSource Connected = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal int Opens;
    internal int Disconnects;
    internal int Connects;

    internal OfflineSession(HvRdpSessionOptions? options = null)
    {
        Session = new(options ?? Options);
        Session.Connected += _ =>
        {
            Interlocked.Increment(ref Connects);
            Connected.TrySetResult();
        };
        Session.Disconnected += d =>
        {
            Interlocked.Increment(ref Disconnects);
            Done.TrySetResult(d);
        };
    }

    internal void Start(Func<int, (Stream, Stream)>? reconnect = null)
    {
        Session.Runtime.StartCore(() =>
        {
            int n = Interlocked.Increment(ref Opens);
            if (n == 1) return (Peer, Writes);
            return reconnect?.Invoke(n) ?? throw new InvalidOperationException("Unexpected reconnect");
        });
        Peer.Activate();
    }

    internal Task Stop() => Task.Run(() => Session.DisposeAsync().AsTask()).WaitAsync(TimeSpan.FromSeconds(8));

    public async ValueTask DisposeAsync()
    {
        try { await Stop().WaitAsync(TimeSpan.FromSeconds(8)); }
        finally
        {
            Peer.End();
            Peer.Dispose();
            Writes.Dispose();
        }
    }
}

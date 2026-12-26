using HvRDP.Channels;

namespace HvRDP.Tests.AudioAndLifecycle;

// Model the library's existing offline fixtures. Never resolve a device or open a transport.
internal static class AudioFixture
{
    internal static readonly HvRdpAudioFormat Mono = new(16000, 1, HvRdpAudioSampleFormat.Signed16LittleEndian);
    internal static readonly HvRdpAudioFormat Stereo = new(48000, 2, HvRdpAudioSampleFormat.Float32LittleEndian);

    internal static byte[] Word(int value) => BitConverter.GetBytes(checked((ushort)value));
    internal static byte[] Dword(uint value) => BitConverter.GetBytes(value);

    internal static byte[] Format(int tag = 1, int ch = 1, int rate = 16000, int bits = 16,
        int? align = null, uint? average = null, int extra = 0)
    {
        int frame = align ?? ch * (bits / 8);
        return [.. Word(tag), .. Word(ch), .. Dword((uint)rate), .. Dword(average ?? (uint)(frame * rate)),
            .. Word(frame), .. Word(bits), .. Word(extra), .. new byte[extra]];
    }

    internal static byte[] Float() => Format(3, 2, 48000, 32);

    internal static byte[] Snd(byte type, byte[] body, int? declared = null) =>
        [type, 0, .. Word(declared ?? body.Length), .. body];

    internal static byte[] PlaybackOffer(params byte[][] entries) =>
        Snd(RdpsndChannel.SndcFormats, [.. new byte[14], .. Word(entries.Length), 0, 8, 0, 0, .. entries.SelectMany(e => e)]);

    internal static byte[] Wave(byte[] data, int tick = 7, byte block = 2, uint media = 100, int index = 0) =>
        Snd(RdpsndChannel.SndcWave2, [.. Word(tick), .. Word(index), block, 0, 0, 0, .. Dword(media), .. data]);

    internal static byte[] Info(int length, int tick = 7, byte block = 2, int index = 0) =>
        Snd(RdpsndChannel.SndcWave, [.. Word(tick), .. Word(index), block, 0, 0, 0, 1, 2, 3, 4], 8 + length);

    internal static byte[] Confirm(int tick = 7, byte block = 2) =>
        [RdpsndChannel.SndcWaveConfirm, 0, 4, 0, .. Word(tick), block, 0];

    internal static byte[] CaptureOffer(params byte[][] entries) =>
        [AudinChannel.MsgSndinFormats, .. Dword((uint)entries.Length), .. Dword((uint)(9 + entries.Sum(f => f.Length))),
            .. entries.SelectMany(e => e)];

    internal static byte[] Open(uint index = 0, uint frames = 160) =>
        [AudinChannel.MsgSndinOpen, .. Dword(frames), .. Dword(index)];

    internal static byte[] Change(uint index) => [AudinChannel.MsgSndinFormatChange, .. Dword(index)];

    internal static void Bind(AudinChannel input, Action<ReadOnlySpan<byte>> send, uint index = 0, uint id = 3)
    {
        var endpoint = input.AcceptChannel(id, send)!;
        endpoint.OnOpen();
        endpoint.OnDataReceived(CaptureOffer(Format(), Float()));
        endpoint.OnDataReceived(Open(index));
    }

    internal static void Violation(Action action) =>
        Assert.AreEqual(HvRdpErrorCode.ProtocolViolation, Assert.ThrowsExactly<HvRdpProtocolException>(action).ErrorCode);

    internal static Task Worker(Action body) =>
        Task.Factory.StartNew(body, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
}

internal sealed class Playback
{
    internal readonly RdpsndChannel Output;
    internal readonly List<byte[]> Replies = [];
    internal readonly List<HvRdpAudioPacket> Packets = [];
    internal readonly List<bool> Available = [];
    internal readonly DrdynvcMux Dynamic;

    internal Playback(params byte[][] formats)
    {
        var mux = new StaticChannelMux((id, chunk) =>
        {
            if (id == 1005) Replies.Add(chunk[8..]);
        });
        Output = new(mux, () => { });
        Dynamic = new(mux);
        Dynamic.RegisterListener(Output);
        mux.Register(Dynamic);
        mux.Register(Output);
        mux.BindServerChannelIds([1004, 1005]);
        Output.AudioReceived += Packets.Add;
        Output.AvailabilityChanged += Available.Add;
        if (formats.Length == 0) return;
        Send(AudioFixture.PlaybackOffer(formats));
        Replies.Clear();
    }

    internal void Send(byte[] pdu) => Output.OnDataReceived(pdu);
    internal void Drain() => Output.DrainPendingEventsOutsideLocks();
    internal void Create(byte id) => Dynamic.OnDataReceived([0x10, id, .. "AUDIO_PLAYBACK_DVC"u8, 0]);
    internal void Data(byte id, byte[] pdu) => Dynamic.OnDataReceived([0x30, id, .. pdu]);
    internal void Close(byte id) => Dynamic.OnDataReceived([0x40, id]);
}

internal sealed class Capture
{
    internal readonly AudinChannel Input = new(() => { });
    internal readonly List<byte[]> Replies = [];
    internal readonly List<bool> Available = [];
    internal Action<byte[]>? Hook;

    internal Capture(bool open = true, uint index = 0)
    {
        Input.AvailabilityChanged += Available.Add;
        Input.AcceptChannel(3, p =>
        {
            var bytes = p.ToArray();
            Replies.Add(bytes);
            Hook?.Invoke(bytes);
        })!.OnOpen();
        if (!open) return;
        Input.OnDataReceived(AudioFixture.CaptureOffer(AudioFixture.Format(), AudioFixture.Float()));
        Input.OnDataReceived(AudioFixture.Open(index));
        Replies.Clear();
    }
}

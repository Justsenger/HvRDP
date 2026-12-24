using System.Buffers;
using System.Buffers.Binary;
using HvRDP.Protocol;

namespace HvRDP.Channels;

/// <summary>
/// Audio Output Virtual Channel (<c>MS-RDPEA</c>) supporting both static <c>rdpsnd</c> and dynamic <c>AUDIO_PLAYBACK_DVC</c>.
/// Accepts <c>WAVE_FORMAT_PCM</c> (16-bit <c>S16LE</c> plus 8-bit→16-bit PCM expansion) and <c>WAVE_FORMAT_IEEE_FLOAT</c>
/// (32-bit <c>F32LE</c>) within <c>[8000..96000]</c> Hz, <c>1..2</c> channels, with accurate <c>SNDC_WAVECONFIRM</c> pacing
/// and a bounded <c>256</c>-packet / <c>4 MiB</c> drop-oldest delivery queue.
/// </summary>
internal sealed class RdpsndChannel : IStaticChannelHandler, IDynamicChannelListener, IHvRdpAudioOutputEndpoint
{
    public const string StaticChannelName = "rdpsnd";
    public const string DynamicChannelName = "AUDIO_PLAYBACK_DVC";

    public const byte SndcWave = 0x02;
    public const byte SndcClose = 0x03;
    public const byte SndcSetVolume = 0x04;
    public const byte SndcWaveConfirm = 0x05;
    public const byte SndcTraining = 0x06;
    public const byte SndcFormats = 0x07;
    public const byte SndcQualityMode = 0x0C;
    public const byte SndcWave2 = 0x0D;

    public const ushort WaveFormatPcm = 0x0001;
    public const ushort WaveFormatIeeeFloat = 0x0003;

    public const uint TsCapsAlive = 0x00000001u;
    public const uint TsCapsVolume = 0x00000002u;
    public const ushort HighQuality = 0x0002;
    public const ushort ChannelVersionWin7 = 0x0006;

    internal readonly record struct NegotiatedWireAudioFormat(
        ushort FormatTag,
        ushort Channels,
        uint SamplesPerSec,
        uint AvgBytesPerSec,
        ushort BlockAlign,
        ushort BitsPerSample,
        HvRdpAudioFormat PublicFormat);

    private sealed class TransportContext(bool isDynamic)
    {
        public bool IsDynamic { get; } = isDynamic;
        public NegotiatedWireAudioFormat[] ClientFormats = [];
        public ushort ServerVersion;
        public bool Ready;
        public bool ExpectingWaveBody;
        public ushort PendingWaveTimestamp;
        public ushort PendingFormatIndex;
        public byte PendingBlockNo;
        public int PendingWaveDataSize;
        public readonly byte[] WavePrefix4 = new byte[4];
    }

    private sealed class DynamicInstance(RdpsndChannel owner, Action<ReadOnlySpan<byte>> sendCallback) : IDynamicChannelInstance
    {
        private readonly TransportContext _ctx = new(isDynamic: true);

        public TransportContext Context => _ctx;
        public Action<ReadOnlySpan<byte>> SendCallback => sendCallback;

        public void OnOpen() => owner.OnDynamicOpen(this);
        public void OnDataReceived(ReadOnlySpan<byte> completePdu) => owner.ProcessPdu(_ctx, sendCallback, completePdu);
        public void OnClose() => owner.OnDynamicClose(this);
    }

    private enum PendingEventKind : byte
    {
        Availability = 1,
        Audio = 2,
    }

    private readonly record struct PendingEvent(PendingEventKind Kind, bool Available, HvRdpAudioPacket? Packet);

    private readonly object _gate = new();
    private readonly StaticChannelMux _staticMux;
    private readonly Action _signalDispatcher;
    private readonly TransportContext _staticCtx = new(isDynamic: false);

    private ushort _staticChannelId;
    private DynamicInstance? _activeDynamic;
    private bool _lastPublishedAvailable;
    private long _packetSequence;
    private long _playbackMs = -1;
    private uint _lastTimestamp;
    private TransportContext? _lastClock;
    private bool _lastWave2;

    // Called under _gate. A duplicate or a small backwards jump must not add a full wrap.
    private long UnwrapTimestamp(TransportContext ctx, ushort wire, uint? audio)
    {
        uint current = audio ?? wire;
        if (_playbackMs < 0)
            _playbackMs = current;
        else if (_lastClock != ctx || _lastWave2 != audio.HasValue)
            _playbackMs++;
        else
        {
            int step = audio.HasValue ? unchecked((int)(current - _lastTimestamp))
                : unchecked((short)(current - _lastTimestamp));
            if (step <= 0)
                return ++_playbackMs;
            _playbackMs += step;
        }
        _lastClock = ctx;
        _lastWave2 = audio.HasValue;
        _lastTimestamp = current;
        return _playbackMs;
    }
    private int _queuedAudioPackets;
    private int _queuedAudioBytes;
    private readonly Queue<PendingEvent> _pendingEvents = new(32);

    public RdpsndChannel(StaticChannelMux staticMux, Action signalDispatcher)
    {
        _staticMux = staticMux;
        _signalDispatcher = signalDispatcher;
    }

    public string Name => StaticChannelName;

    public string ChannelName => DynamicChannelName;

    public uint Options =>
        GccConference.ChannelOptionInitialized |
        GccConference.ChannelOptionEncryptRdp;

    public bool IsAvailable
    {
        get
        {
            lock (_gate)
                return IsAvailableLocked;
        }
    }

    public event Action<bool>? AvailabilityChanged;
    public event Action<HvRdpAudioPacket>? AudioReceived;

    private bool IsAvailableLocked =>
        (_activeDynamic is not null && _activeDynamic.Context.Ready) || _staticCtx.Ready;

    public void OnConnected(ushort channelId)
    {
        lock (_gate)
        {
            _staticChannelId = channelId;
            ResetTransportContext(_staticCtx);
        }
    }

    public void OnDisconnected()
    {
        bool signal;
        lock (_gate)
        {
            _staticChannelId = 0;
            _activeDynamic = null;
            ResetTransportContext(_staticCtx);
            _queuedAudioPackets = 0;
            _queuedAudioBytes = 0;
            _pendingEvents.Clear();
            signal = UpdateAvailabilityLocked();
        }

        if (signal)
            _signalDispatcher();
    }

    public void OnDataReceived(ReadOnlySpan<byte> completePdu)
    {
        ushort chId;
        lock (_gate)
        {
            chId = _staticChannelId;
        }

        if (chId == 0)
            return;

        ProcessPdu(_staticCtx, pdu => _staticMux.SendChannelPdu(chId, pdu), completePdu);
    }

    public IDynamicChannelInstance? AcceptChannel(uint dynamicChannelId, Action<ReadOnlySpan<byte>> sendCallback)
    {
        _ = dynamicChannelId;
        return new DynamicInstance(this, sendCallback);
    }

    private void OnDynamicOpen(DynamicInstance inst)
    {
        lock (_gate)
        {
            _activeDynamic = inst;
        }
    }

    private void OnDynamicClose(DynamicInstance inst)
    {
        bool signal = false;
        lock (_gate)
        {
            if (ReferenceEquals(_activeDynamic, inst))
            {
                _activeDynamic = null;
                signal = UpdateAvailabilityLocked();
            }
        }

        if (signal)
            _signalDispatcher();
    }

    private void ProcessPdu(TransportContext ctx, Action<ReadOnlySpan<byte>> send, ReadOnlySpan<byte> pdu)
    {
        // SNDC_WAVE second PDU: first 4 bytes are dummy pad replaced by WavePrefix4 from WaveInfo!
        if (ctx.ExpectingWaveBody)
        {
            ctx.ExpectingWaveBody = false;
            if (pdu.Length < 4 || pdu.Length < ctx.PendingWaveDataSize)
                throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Truncated RDPSND WaveData PDU.");

            byte[] fullWave = new byte[ctx.PendingWaveDataSize];
            if (ctx.PendingWaveDataSize > 0)
            {
                int prefixLen = Math.Min(4, ctx.PendingWaveDataSize);
                ctx.WavePrefix4.AsSpan(0, prefixLen).CopyTo(fullWave);
                if (ctx.PendingWaveDataSize > 4)
                    pdu.Slice(4, ctx.PendingWaveDataSize - 4).CopyTo(fullWave.AsSpan(4));
            }

            HandleDecodedWaveSamples(ctx, send, ctx.PendingFormatIndex, ctx.PendingWaveTimestamp, ctx.PendingBlockNo, fullWave);
            return;
        }

        if (pdu.Length < 4)
            throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Truncated RDPSND PDU header.");

        byte msgType = pdu[0];
        ushort bodySize = BinaryPrimitives.ReadUInt16LittleEndian(pdu[2..4]);
        ReadOnlySpan<byte> body = pdu[4..];

        if (msgType == SndcWave)
        {
            HandleWaveInfo(ctx, body, bodySize);
            return;
        }

        if (bodySize > body.Length)
            throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, $"RDPSND PDU 0x{msgType:X2} declared BodySize={bodySize} > available={body.Length}.");
        body = body[..bodySize];

        switch (msgType)
        {
            case SndcFormats:
                HandleServerFormats(ctx, send, body);
                break;

            case SndcTraining:
                HandleTraining(send, body);
                break;

            case SndcWave2:
                HandleWave2(ctx, send, body);
                break;

            case SndcClose:
            case SndcSetVolume:
                break;
        }
    }

    private void HandleServerFormats(TransportContext ctx, Action<ReadOnlySpan<byte>> send, ReadOnlySpan<byte> body)
    {
        if (body.Length < 20)
            throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Truncated SNDC_FORMATS.");

        ushort numFormats = BinaryPrimitives.ReadUInt16LittleEndian(body[14..16]);
        // wVersion follows the one-byte cLastBlockConfirmed and precedes bPad.
        ushort serverVersion = BinaryPrimitives.ReadUInt16LittleEndian(body[17..19]);
        ReadOnlySpan<byte> cursor = body[20..];

        var supported = new List<NegotiatedWireAudioFormat>(Math.Min((int)numFormats, 32));
        for (int i = 0; i < numFormats; i++)
        {
            if (cursor.Length < 18)
                throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Truncated AUDIO_FORMAT in SNDC_FORMATS.");

            ushort tag = BinaryPrimitives.ReadUInt16LittleEndian(cursor[0..2]);
            ushort ch = BinaryPrimitives.ReadUInt16LittleEndian(cursor[2..4]);
            uint rate = BinaryPrimitives.ReadUInt32LittleEndian(cursor[4..8]);
            uint avgBytes = BinaryPrimitives.ReadUInt32LittleEndian(cursor[8..12]);
            ushort blockAlign = BinaryPrimitives.ReadUInt16LittleEndian(cursor[12..14]);
            ushort bits = BinaryPrimitives.ReadUInt16LittleEndian(cursor[14..16]);
            ushort cbSize = BinaryPrimitives.ReadUInt16LittleEndian(cursor[16..18]);
            if (18 + cbSize > cursor.Length)
                throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Truncated AUDIO_FORMAT extra data in SNDC_FORMATS.");

            cursor = cursor[(18 + cbSize)..];

            if (TryMapSupportedFormat(tag, ch, rate, avgBytes, blockAlign, bits, out NegotiatedWireAudioFormat mapped) &&
                supported.Count < 64)
            {
                supported.Add(mapped);
            }
        }

        byte[] replyFormats = BuildClientFormatsPdu(supported, Math.Min(serverVersion, (ushort)8));
        byte[]? qualityPdu = serverVersion >= ChannelVersionWin7 ? BuildQualityModePdu() : null;

        bool signal;
        lock (_gate)
        {
            ctx.ServerVersion = serverVersion;
            ctx.ClientFormats = supported.ToArray();
            ctx.Ready = ctx.ClientFormats.Length > 0;
            signal = UpdateAvailabilityLocked();
        }

        send(replyFormats);
        if (qualityPdu is not null)
            send(qualityPdu);

        if (signal)
            _signalDispatcher();
    }

    private static void HandleTraining(Action<ReadOnlySpan<byte>> send, ReadOnlySpan<byte> body)
    {
        if (body.Length < 4)
            throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Truncated SNDC_TRAINING.");

        ushort wTimeStamp = BinaryPrimitives.ReadUInt16LittleEndian(body[0..2]);
        ushort wPackSize = BinaryPrimitives.ReadUInt16LittleEndian(body[2..4]);

        Span<byte> confirm = stackalloc byte[8];
        confirm[0] = SndcTraining;
        confirm[1] = 0;
        BinaryPrimitives.WriteUInt16LittleEndian(confirm[2..4], 4);
        BinaryPrimitives.WriteUInt16LittleEndian(confirm[4..6], wTimeStamp);
        BinaryPrimitives.WriteUInt16LittleEndian(confirm[6..8], wPackSize);
        send(confirm);
    }

    private static void HandleWaveInfo(TransportContext ctx, ReadOnlySpan<byte> body, ushort bodySize)
    {
        if (body.Length < 12 || bodySize < 8)
            throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Truncated SNDC_WAVE WaveInfo PDU.");

        ushort ts = BinaryPrimitives.ReadUInt16LittleEndian(body[0..2]);
        ushort fmtNo = BinaryPrimitives.ReadUInt16LittleEndian(body[2..4]);
        byte blockNo = body[4];
        if (fmtNo >= ctx.ClientFormats.Length)
            throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, $"SNDC_WAVE format index {fmtNo} out of bounds ({ctx.ClientFormats.Length}).");

        ctx.PendingWaveTimestamp = ts;
        ctx.PendingFormatIndex = fmtNo;
        ctx.PendingBlockNo = blockNo;
        ctx.PendingWaveDataSize = bodySize - 8;
        body.Slice(8, 4).CopyTo(ctx.WavePrefix4);
        ctx.ExpectingWaveBody = true;
    }

    private void HandleWave2(TransportContext ctx, Action<ReadOnlySpan<byte>> send, ReadOnlySpan<byte> body)
    {
        if (body.Length < 12)
            throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Truncated SNDC_WAVE2.");

        ushort ts = BinaryPrimitives.ReadUInt16LittleEndian(body[0..2]);
        ushort fmtNo = BinaryPrimitives.ReadUInt16LittleEndian(body[2..4]);
        byte blockNo = body[4];
        uint audioTs = BinaryPrimitives.ReadUInt32LittleEndian(body[8..12]);
        if (fmtNo >= ctx.ClientFormats.Length)
            throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, $"SNDC_WAVE2 format index {fmtNo} out of bounds ({ctx.ClientFormats.Length}).");

        HandleDecodedWaveSamples(ctx, send, fmtNo, ts, blockNo, body[12..], audioTs);
    }

    private void HandleDecodedWaveSamples(
        TransportContext ctx,
        Action<ReadOnlySpan<byte>> send,
        ushort formatIndex,
        ushort wireTimestamp,
        byte blockNo,
        ReadOnlySpan<byte> rawSamples,
        uint? audioTimestampMs = null)
    {
        if (rawSamples.Length > HvRdpLimits.MaxAudioPacketBytes)
            throw new HvRdpProtocolException(HvRdpErrorCode.QuotaExceeded, $"RDPSND wave sample size {rawSamples.Length} exceeds {HvRdpLimits.MaxAudioPacketBytes}.");

        // The server subtracts this exact 16-bit tick from GetTickCount. WAVE2 media time is separate.
        Span<byte> confirm = stackalloc byte[8];
        confirm[0] = SndcWaveConfirm;
        confirm[1] = 0;
        BinaryPrimitives.WriteUInt16LittleEndian(confirm[2..4], 4);
        BinaryPrimitives.WriteUInt16LittleEndian(confirm[4..6], wireTimestamp);
        confirm[6] = blockNo;
        confirm[7] = 0;
        send(confirm);

        if (rawSamples.IsEmpty)
            return;

        NegotiatedWireAudioFormat fmt = ctx.ClientFormats[formatIndex];
        if (fmt.BlockAlign <= 0 || rawSamples.Length % fmt.BlockAlign != 0)
            return;

        byte[] pcmOut;
        if (fmt.FormatTag == WaveFormatPcm && fmt.BitsPerSample == 8)
        {
            pcmOut = UpconvertUnsigned8ToSigned16Pcm(rawSamples);
        }
        else
        {
            pcmOut = rawSamples.ToArray();
        }

        if (pcmOut.Length > HvRdpLimits.MaxAudioPacketBytes)
            return;

        bool signal = false;
        lock (_gate)
        {
            // Ignore static channel duplicates if dynamic channel is active.
            if (!ctx.IsDynamic && _activeDynamic is not null && _activeDynamic.Context.Ready)
                return;

            DropOldestAudioPacketsIfFullLocked(pcmOut.Length);

            long seq = ++_packetSequence;
            TimeSpan ts = TimeSpan.FromMilliseconds(UnwrapTimestamp(ctx, wireTimestamp, audioTimestampMs));
            var pkt = new HvRdpAudioPacket(fmt.PublicFormat, pcmOut, seq, ts);
            _pendingEvents.Enqueue(new PendingEvent(PendingEventKind.Audio, false, pkt));
            _queuedAudioPackets++;
            _queuedAudioBytes += pcmOut.Length;
            signal = true;
        }

        if (signal)
            _signalDispatcher();
    }

    public static byte[] UpconvertUnsigned8ToSigned16Pcm(ReadOnlySpan<byte> u8Samples)
    {
        byte[] s16 = new byte[u8Samples.Length * 2];
        Span<byte> dst = s16;
        for (int i = 0; i < u8Samples.Length; i++)
        {
            short sample = (short)((u8Samples[i] - 128) << 8);
            BinaryPrimitives.WriteInt16LittleEndian(dst.Slice(i * 2, 2), sample);
        }
        return s16;
    }

    public static bool TryMapSupportedFormat(
        ushort formatTag,
        ushort channels,
        uint sampleRate,
        uint avgBytesPerSec,
        ushort blockAlign,
        ushort bitsPerSample,
        out NegotiatedWireAudioFormat result)
    {
        result = default;
        if (channels is < 1 or > HvRdpLimits.MaxAudioChannels ||
            sampleRate < HvRdpLimits.MinAudioSampleRate ||
            sampleRate > HvRdpLimits.MaxAudioSampleRate)
        {
            return false;
        }

        if (formatTag == WaveFormatPcm && bitsPerSample is 16 or 8)
        {
            int expectedAlign = channels * (bitsPerSample / 8);
            if (blockAlign != expectedAlign)
                return false;

            result = new NegotiatedWireAudioFormat(
                formatTag,
                channels,
                sampleRate,
                avgBytesPerSec != 0 ? avgBytesPerSec : sampleRate * (uint)expectedAlign,
                blockAlign,
                bitsPerSample,
                new HvRdpAudioFormat(sampleRate, channels, HvRdpAudioSampleFormat.Signed16LittleEndian));
            return true;
        }

        if (formatTag == WaveFormatIeeeFloat && bitsPerSample == 32)
        {
            int expectedAlign = channels * 4;
            if (blockAlign != expectedAlign)
                return false;

            result = new NegotiatedWireAudioFormat(
                formatTag,
                channels,
                sampleRate,
                avgBytesPerSec != 0 ? avgBytesPerSec : sampleRate * (uint)expectedAlign,
                blockAlign,
                bitsPerSample,
                new HvRdpAudioFormat(sampleRate, channels, HvRdpAudioSampleFormat.Float32LittleEndian));
            return true;
        }

        return false;
    }

    public void DrainPendingEventsOutsideLocks()
    {
        while (true)
        {
            PendingEvent evt;
            lock (_gate)
            {
                if (_pendingEvents.Count == 0)
                    break;

                evt = _pendingEvents.Dequeue();
                if (evt.Kind == PendingEventKind.Audio && evt.Packet is not null)
                {
                    _queuedAudioPackets = Math.Max(0, _queuedAudioPackets - 1);
                    _queuedAudioBytes = Math.Max(0, _queuedAudioBytes - evt.Packet.PcmBytes.Length);
                }
            }

            if (evt.Kind == PendingEventKind.Availability)
                HvRdpSession.RaiseEventSafely(AvailabilityChanged, evt.Available);
            else if (evt.Packet is not null)
                HvRdpSession.RaiseEventSafely(AudioReceived, evt.Packet);
        }
    }

    private void DropOldestAudioPacketsIfFullLocked(int incomingBytes)
    {
        if (_queuedAudioPackets < HvRdpLimits.MaxAudioOutputQueueCount &&
            _queuedAudioBytes + incomingBytes <= HvRdpLimits.MaxAudioOutputQueueBytes)
        {
            return;
        }

        int count = _pendingEvents.Count;
        for (int i = 0; i < count; i++)
        {
            PendingEvent e = _pendingEvents.Dequeue();
            if (e.Kind == PendingEventKind.Audio &&
                e.Packet is not null &&
                (_queuedAudioPackets >= HvRdpLimits.MaxAudioOutputQueueCount ||
                 _queuedAudioBytes + incomingBytes > HvRdpLimits.MaxAudioOutputQueueBytes))
            {
                _queuedAudioPackets = Math.Max(0, _queuedAudioPackets - 1);
                _queuedAudioBytes = Math.Max(0, _queuedAudioBytes - e.Packet.PcmBytes.Length);
                continue;
            }

            _pendingEvents.Enqueue(e);
        }
    }

    private static byte[] BuildClientFormatsPdu(List<NegotiatedWireAudioFormat> formats, ushort version)
    {
        int bodySize = 20 + formats.Count * 18;
        byte[] pdu = new byte[4 + bodySize];
        Span<byte> s = pdu;

        s[0] = SndcFormats;
        s[1] = 0;
        BinaryPrimitives.WriteUInt16LittleEndian(s[2..4], checked((ushort)bodySize));

        BinaryPrimitives.WriteUInt32LittleEndian(s[4..8], TsCapsAlive);
        BinaryPrimitives.WriteUInt32LittleEndian(s[8..12], 0xFFFFFFFFu); // dwVolume
        BinaryPrimitives.WriteUInt32LittleEndian(s[12..16], 0u);         // dwPitch
        BinaryPrimitives.WriteUInt16LittleEndian(s[16..18], 0);          // wDGramPort
        BinaryPrimitives.WriteUInt16LittleEndian(s[18..20], (ushort)formats.Count);
        s[20] = 0; // cLastBlockConfirmed
        BinaryPrimitives.WriteUInt16LittleEndian(s[21..23], version == 0 ? (ushort)6 : version);
        s[23] = 0; // bPad

        int off = 24;
        for (int i = 0; i < formats.Count; i++)
        {
            NegotiatedWireAudioFormat f = formats[i];
            Span<byte> fs = s.Slice(off, 18);
            BinaryPrimitives.WriteUInt16LittleEndian(fs[0..2], f.FormatTag);
            BinaryPrimitives.WriteUInt16LittleEndian(fs[2..4], f.Channels);
            BinaryPrimitives.WriteUInt32LittleEndian(fs[4..8], f.SamplesPerSec);
            BinaryPrimitives.WriteUInt32LittleEndian(fs[8..12], f.AvgBytesPerSec);
            BinaryPrimitives.WriteUInt16LittleEndian(fs[12..14], f.BlockAlign);
            BinaryPrimitives.WriteUInt16LittleEndian(fs[14..16], f.BitsPerSample);
            BinaryPrimitives.WriteUInt16LittleEndian(fs[16..18], 0); // cbSize = 0
            off += 18;
        }

        return pdu;
    }

    private static byte[] BuildQualityModePdu()
    {
        byte[] pdu = new byte[8];
        pdu[0] = SndcQualityMode;
        pdu[1] = 0;
        BinaryPrimitives.WriteUInt16LittleEndian(pdu.AsSpan(2, 2), 4);
        BinaryPrimitives.WriteUInt16LittleEndian(pdu.AsSpan(4, 2), HighQuality);
        BinaryPrimitives.WriteUInt16LittleEndian(pdu.AsSpan(6, 2), 0);
        return pdu;
    }

    private static void ResetTransportContext(TransportContext ctx)
    {
        ctx.ClientFormats = [];
        ctx.ServerVersion = 0;
        ctx.Ready = false;
        ctx.ExpectingWaveBody = false;
        ctx.PendingWaveDataSize = 0;
    }

    private bool UpdateAvailabilityLocked()
    {
        bool current = IsAvailableLocked;
        if (current == _lastPublishedAvailable)
            return false;

        _lastPublishedAvailable = current;
        _pendingEvents.Enqueue(new PendingEvent(PendingEventKind.Availability, current, null));
        return true;
    }
}

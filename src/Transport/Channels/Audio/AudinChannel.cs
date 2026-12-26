using System.Buffers.Binary;

namespace HvRDP.Channels;

/// <summary>
/// Audio Input Dynamic Virtual Channel (<c>AUDIO_INPUT</c>) implementing <see cref="IHvRdpAudioInputEndpoint"/>.
/// Negotiates <c>S16LE</c> / <c>F32LE</c> formats (<c>[8000..96000]</c> Hz, <c>1..2</c> ch), enforces a bounded
/// <c>64</c>-packet / <c>1 MiB</c> outbound capture queue, and maintains a generation + in-flight drain barrier on close
/// that prevents use-after-close races across threads while avoiding self-deadlock on re-entrant close.
/// </summary>
internal sealed class AudinChannel : ISingleInstanceChannel, IDynamicChannelInstance, IHvRdpAudioInputEndpoint
{
    public const string DvcChannelName = "AUDIO_INPUT";

    public const byte MsgSndinVersion = 0x01;
    public const byte MsgSndinFormats = 0x02;
    public const byte MsgSndinOpen = 0x03;
    public const byte MsgSndinOpenReply = 0x04;
    public const byte MsgSndinDataIncoming = 0x05;
    public const byte MsgSndinData = 0x06;
    public const byte MsgSndinFormatChange = 0x07;

    private readonly object _gate = new();
    private readonly object _wireGate = new();
    private bool _draining;
    private readonly Action _signalDispatcher;

    private Action<ReadOnlySpan<byte>>? _sendCallback;
    private RdpsndChannel.NegotiatedWireAudioFormat[] _clientFormats = [];
    private HvRdpAudioFormat? _activeFormat;
    private uint _framesPerPacket;
    private bool _isOpen;
    private bool _deviceOpenedByServer;
    private bool _lastPublishedAvailable;
    private HvRdpAudioFormat? _lastPublishedFormat;

    private uint _generation;

    private readonly Queue<(uint Generation, HvRdpAudioFormat Format, byte[] Pdu)> _outboundQueue = new(16);
    private int _outboundBytes;
    private readonly Queue<bool> _pendingAvailabilityEvents = new(4);

    public AudinChannel(Action signalDispatcher)
    {
        _signalDispatcher = signalDispatcher;
    }

    public string ChannelName => DvcChannelName;

    public bool IsAvailable
    {
        get
        {
            lock (_gate)
                return IsAvailableLocked;
        }
    }

    public HvRdpAudioFormat? ActiveFormat
    {
        get
        {
            lock (_gate)
                return IsAvailableLocked ? _activeFormat : null;
        }
    }

    public uint FramesPerPacket
    {
        get
        {
            lock (_gate)
                return _framesPerPacket;
        }
    }

    public event Action<bool>? AvailabilityChanged;

    private bool IsAvailableLocked => _isOpen && _deviceOpenedByServer && _activeFormat.HasValue && _sendCallback is not null;

    public IDynamicChannelInstance? AcceptChannel(uint dynamicChannelId, Action<ReadOnlySpan<byte>> sendCallback)
    {
        _ = dynamicChannelId;
        lock (_wireGate)
        lock (_gate)
        {
            _generation++;
            _sendCallback = sendCallback;
            _clientFormats = [];
            _activeFormat = null;
            _framesPerPacket = 0;
            _isOpen = false;
            _deviceOpenedByServer = false;
            _outboundQueue.Clear();
            _outboundBytes = 0;
        }
        return this;
    }

    public void OnOpen()
    {
        lock (_gate)
        {
            _isOpen = true;
        }
    }

    public void OnClose()
    {
        bool signal;
        lock (_wireGate)
        lock (_gate)
        {
            _generation++;
            _isOpen = false;
            _deviceOpenedByServer = false;
            _activeFormat = null;
            _sendCallback = null;
            _outboundQueue.Clear();
            _outboundBytes = 0;

            signal = UpdateAvailabilityLocked();
        }

        if (signal)
            _signalDispatcher();
    }

    public void OnDataReceived(ReadOnlySpan<byte> completePdu)
    {
        lock (_wireGate) ProcessControl(completePdu);
    }

    private void ProcessControl(ReadOnlySpan<byte> completePdu)
    {
        if (completePdu.IsEmpty)
            return;

        byte msgId = completePdu[0];
        ReadOnlySpan<byte> body = completePdu[1..];

        switch (msgId)
        {
            case MsgSndinVersion:
                HandleVersion(body);
                break;

            case MsgSndinFormats:
                HandleServerFormats(body);
                break;

            case MsgSndinOpen:
                HandleOpen(body);
                break;

            case MsgSndinFormatChange:
                HandleFormatChange(body);
                break;
        }
    }

    public bool SendAudio(HvRdpAudioFormat format, ReadOnlySpan<byte> pcmBytes)
    {
        if (!format.IsValid ||
            pcmBytes.IsEmpty ||
            pcmBytes.Length > HvRdpLimits.MaxAudioPacketBytes ||
            pcmBytes.Length > HvRdpLimits.MaxAudioInputQueueBytes ||
            pcmBytes.Length % format.BlockAlign != 0)
        {
            return false;
        }

        lock (_gate)
        {
            if (!IsAvailableLocked || _activeFormat != format)
                return false;

            while (_outboundQueue.Count > 0 &&
                   (_outboundQueue.Count >= HvRdpLimits.MaxAudioInputQueueCount ||
                    _outboundBytes + pcmBytes.Length > HvRdpLimits.MaxAudioInputQueueBytes))
            {
                var dropped = _outboundQueue.Dequeue();
                _outboundBytes -= dropped.Pdu.Length - 1;
            }

            byte[] dataPdu = new byte[1 + pcmBytes.Length];
            dataPdu[0] = MsgSndinData;
            pcmBytes.CopyTo(dataPdu.AsSpan(1));
            _outboundQueue.Enqueue((_generation, format, dataPdu));
            _outboundBytes += pcmBytes.Length;
        }

        FlushPendingOutbound();
        return true;
    }

    internal void FlushPendingOutbound()
    {
        lock (_wireGate)
        {
            if (_draining) return;
            _draining = true;
            try
            {
                while (true)
                {
                    Action<ReadOnlySpan<byte>> send;
                    (uint Generation, HvRdpAudioFormat Format, byte[] Pdu) block;
                    lock (_gate)
                    {
                        if (!IsAvailableLocked || _sendCallback is null || !_outboundQueue.TryDequeue(out block))
                            return;
                        _outboundBytes -= block.Pdu.Length - 1;
                        if (block.Generation != _generation || block.Format != _activeFormat) continue;
                        send = _sendCallback;
                    }
                    send([MsgSndinDataIncoming]);
                    // The callback may have synchronously closed or renegotiated the channel.
                    lock (_gate)
                        if (block.Generation != _generation || block.Format != _activeFormat || !IsAvailableLocked)
                            continue;
                    send(block.Pdu);
                }
            }
            finally { _draining = false; }
        }
    }

    public void DrainPendingEventsOutsideLocks()
    {
        while (true)
        {
            bool avail;
            lock (_gate)
            {
                if (_pendingAvailabilityEvents.Count == 0)
                    break;
                avail = _pendingAvailabilityEvents.Dequeue();
            }

            EventDispatch.Raise(AvailabilityChanged, avail);
        }
    }

    private void HandleVersion(ReadOnlySpan<byte> body)
    {
        if (body.Length < 4)
            throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Truncated MSG_SNDIN_VERSION.");

        uint serverVer = BinaryPrimitives.ReadUInt32LittleEndian(body[0..4]);
        if (serverVer == 0)
            throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "MSG_SNDIN_VERSION advertised 0.");

        uint clientVer = Math.Min(serverVer, 2u);
        Action<ReadOnlySpan<byte>>? sender;
        lock (_gate)
        {
            sender = _sendCallback;
        }

        if (sender is not null)
        {
            Span<byte> resp = stackalloc byte[5];
            resp[0] = MsgSndinVersion;
            BinaryPrimitives.WriteUInt32LittleEndian(resp[1..5], clientVer);
            sender(resp);
        }
    }

    private void HandleServerFormats(ReadOnlySpan<byte> body)
    {
        if (body.Length < 8)
            throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Truncated MSG_SNDIN_FORMATS.");

        uint numFormats = BinaryPrimitives.ReadUInt32LittleEndian(body[0..4]);
        ReadOnlySpan<byte> cursor = body[8..];

        var supported = new List<RdpsndChannel.NegotiatedWireAudioFormat>((int)Math.Min(numFormats, 32u));
        for (uint i = 0; i < numFormats; i++)
        {
            if (cursor.Length < 18)
                throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Truncated AUDIO_FORMAT in MSG_SNDIN_FORMATS.");

            ushort tag = BinaryPrimitives.ReadUInt16LittleEndian(cursor[0..2]);
            ushort ch = BinaryPrimitives.ReadUInt16LittleEndian(cursor[2..4]);
            uint rate = BinaryPrimitives.ReadUInt32LittleEndian(cursor[4..8]);
            uint avgBytes = BinaryPrimitives.ReadUInt32LittleEndian(cursor[8..12]);
            ushort blockAlign = BinaryPrimitives.ReadUInt16LittleEndian(cursor[12..14]);
            ushort bits = BinaryPrimitives.ReadUInt16LittleEndian(cursor[14..16]);
            ushort cbSize = BinaryPrimitives.ReadUInt16LittleEndian(cursor[16..18]);
            if (18 + cbSize > cursor.Length)
                throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Truncated AUDIO_FORMAT extra bytes in MSG_SNDIN_FORMATS.");

            cursor = cursor[(18 + cbSize)..];

            // Audin accepts direct S16LE (16-bit PCM) and F32LE (32-bit IEEE float).
            if ((tag == RdpsndChannel.WaveFormatPcm && bits == 16 ||
                 tag == RdpsndChannel.WaveFormatIeeeFloat && bits == 32) &&
                RdpsndChannel.TryMapSupportedFormat(tag, ch, rate, avgBytes, blockAlign, bits, out var mapped) &&
                supported.Count < 64)
            {
                supported.Add(mapped);
            }
        }

        byte[] formatsPdu = BuildClientFormatsPdu(supported);
        Action<ReadOnlySpan<byte>>? sender;
        uint gen;
        lock (_gate)
        {
            _clientFormats = supported.ToArray();
            sender = _sendCallback;
            gen = _generation;
        }

        if (sender is not null)
        {
            sender([MsgSndinDataIncoming]);
            bool stillActive;
            lock (_gate)
            {
                stillActive = _isOpen && _generation == gen && ReferenceEquals(_sendCallback, sender);
            }
            if (stillActive)
                sender(formatsPdu);
        }
    }

    private void HandleOpen(ReadOnlySpan<byte> body)
    {
        if (body.Length < 8)
            throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Truncated MSG_SNDIN_OPEN.");

        uint framesPerPacket = BinaryPrimitives.ReadUInt32LittleEndian(body[0..4]);
        uint initialFormat = BinaryPrimitives.ReadUInt32LittleEndian(body[4..8]);

        Action<ReadOnlySpan<byte>>? sender;
        bool signal = false;
        uint openHResult;
        uint gen;

        lock (_gate)
        {
            gen = ++_generation;
            _outboundQueue.Clear();
            _outboundBytes = 0;
            sender = _sendCallback;
            if (framesPerPacket >= int.MaxValue || initialFormat >= (uint)_clientFormats.Length)
            {
                _deviceOpenedByServer = false;
                _activeFormat = null;
                openHResult = 0x80070057u; // E_INVALIDARG
                signal = UpdateAvailabilityLocked();
            }
            else
            {
                _framesPerPacket = framesPerPacket;
                _activeFormat = _clientFormats[initialFormat].PublicFormat;
                _deviceOpenedByServer = true;
                openHResult = 0u; // S_OK
                signal = UpdateAvailabilityLocked();
            }
        }

        if (sender is not null)
        {
            bool stillActive = true;
            if (openHResult == 0u)
            {
                Span<byte> fmtChange = stackalloc byte[5];
                fmtChange[0] = MsgSndinFormatChange;
                BinaryPrimitives.WriteUInt32LittleEndian(fmtChange[1..5], initialFormat);
                sender(fmtChange);
                lock (_gate)
                {
                    stillActive = _isOpen && _generation == gen && ReferenceEquals(_sendCallback, sender);
                }
            }

            if (stillActive)
            {
                Span<byte> openReply = stackalloc byte[5];
                openReply[0] = MsgSndinOpenReply;
                BinaryPrimitives.WriteUInt32LittleEndian(openReply[1..5], openHResult);
                sender(openReply);
            }
        }

        if (signal)
            _signalDispatcher();
    }

    private void HandleFormatChange(ReadOnlySpan<byte> body)
    {
        if (body.Length < 4)
            throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Truncated MSG_SNDIN_FORMATCHANGE.");

        uint newFormat = BinaryPrimitives.ReadUInt32LittleEndian(body[0..4]);
        Action<ReadOnlySpan<byte>>? sender = null;
        bool signal;

        lock (_gate)
        {
            if (newFormat >= (uint)_clientFormats.Length)
                return;

            _generation++;
            _activeFormat = _clientFormats[newFormat].PublicFormat;
            _outboundQueue.Clear();
            _outboundBytes = 0;
            sender = _sendCallback;
            signal = UpdateAvailabilityLocked();
        }

        if (sender is not null)
        {
            Span<byte> ack = stackalloc byte[5];
            ack[0] = MsgSndinFormatChange;
            BinaryPrimitives.WriteUInt32LittleEndian(ack[1..5], newFormat);
            sender(ack);
        }

        if (signal)
            _signalDispatcher();
    }

    private static byte[] BuildClientFormatsPdu(List<RdpsndChannel.NegotiatedWireAudioFormat> formats)
    {
        int totalSize = 1 + 8 + formats.Count * 18;
        byte[] pdu = new byte[totalSize];
        Span<byte> s = pdu;

        s[0] = MsgSndinFormats;
        BinaryPrimitives.WriteUInt32LittleEndian(s[1..5], (uint)formats.Count);
        BinaryPrimitives.WriteUInt32LittleEndian(s[5..9], (uint)totalSize);

        int off = 9;
        for (int i = 0; i < formats.Count; i++)
        {
            var f = formats[i];
            Span<byte> fs = s.Slice(off, 18);
            BinaryPrimitives.WriteUInt16LittleEndian(fs[0..2], f.FormatTag);
            BinaryPrimitives.WriteUInt16LittleEndian(fs[2..4], f.Channels);
            BinaryPrimitives.WriteUInt32LittleEndian(fs[4..8], f.SamplesPerSec);
            BinaryPrimitives.WriteUInt32LittleEndian(fs[8..12], f.AvgBytesPerSec);
            BinaryPrimitives.WriteUInt16LittleEndian(fs[12..14], f.BlockAlign);
            BinaryPrimitives.WriteUInt16LittleEndian(fs[14..16], f.BitsPerSample);
            BinaryPrimitives.WriteUInt16LittleEndian(fs[16..18], 0);
            off += 18;
        }

        return pdu;
    }

    private bool UpdateAvailabilityLocked()
    {
        bool current = IsAvailableLocked;
        HvRdpAudioFormat? currentFmt = current ? _activeFormat : null;
        if (current == _lastPublishedAvailable && currentFmt == _lastPublishedFormat)
            return false;

        _lastPublishedAvailable = current;
        _lastPublishedFormat = currentFmt;
        _pendingAvailabilityEvents.Enqueue(current);
        return true;
    }
}

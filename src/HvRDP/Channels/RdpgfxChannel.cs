using System.Buffers.Binary;
using HvRDP.Graphics.D3D11;

namespace HvRDP.Channels;

/// <summary>
/// Remote Desktop Protocol: Graphics Pipeline Extension (<c>MS-RDPEGFX</c>) client channel over DVC
/// <c>"Microsoft::Windows::RDS::Graphics"</c>, supporting versions <c>8.0</c> through <c>11.5</c>,
/// per-message ZGFX decompression, multi-PDU batching, capability negotiation across <see cref="HvRdpQualityMode"/>,
/// <c>AVC420</c>/<c>AVC444</c>/<c>AVC444v2</c>/<c>HEVC420</c> metablock parsing, and frame acknowledgments.
/// </summary>
internal sealed class RdpgfxChannel : ISingleInstanceChannel
{
    internal struct AvcRollover
    {
        private sealed class State
        {
            internal ushort Width, Height, Last, Retained;
            internal byte Format;
            internal bool Pending;
        }

        private Dictionary<ushort, State>? _states;
        private bool _inFrame;

        internal static bool Video(ushort id) => id is RdpgfxCodecIds.Avc420 or RdpgfxCodecIds.Avc444
            or RdpgfxCodecIds.Avc444V2 or RdpgfxCodecIds.Hevc420;

        internal void Confirm(bool replacement, bool[]? allowed = null)
        {
            _inFrame = false;
            if (_states is null) return;
            foreach (var state in _states.Values)
            {
                // Only a codec actually decoded on this surface may survive its withdrawal.
                state.Retained = replacement && Video(state.Last) && allowed?[state.Last] != true
                    ? state.Last : (ushort)0;
                state.Last = 0;
                state.Pending = false;
            }
        }

        internal void BeginFrame() { EndFrame(); _inFrame = true; }

        internal void EndFrame()
        {
            if (_inFrame && _states is not null)
                foreach (var state in _states.Values)
                    if (state.Pending) { state.Retained = 0; state.Pending = false; }
            _inFrame = false;
        }

        internal readonly bool Allows(ushort id, ushort codec) =>
            Video(codec) && _states is not null && _states.TryGetValue(id, out var state) && state.Retained == codec;

        internal void Created(ushort id, ushort width, ushort height, byte format)
        {
            _states ??= [];
            if (!_states.TryGetValue(id, out var s) || s.Width != width || s.Height != height || s.Format != format)
                _states[id] = new State { Width = width, Height = height, Format = format };
        }

        internal void Deleted(ushort id) => _states?.Remove(id);

        internal void Decoded(ushort id, ushort codec, HvRdpRect rect = default)
        {
            _states ??= [];
            if (!_states.TryGetValue(id, out var s))
            {
                if (!Video(codec))
                {
                    foreach (var active in _states.Values)
                    {
                        active.Last = active.Retained = 0;
                        active.Pending = false;
                    }
                    return;
                }
                _states[id] = s = new State();
            }
            bool partialCodec = codec is RdpgfxCodecIds.ClearCodec or RdpgfxCodecIds.Uncompressed or RdpgfxCodecIds.Planar;
            if (partialCodec && !rect.IsEmpty && rect.IsWithin(s.Width, s.Height) &&
                (rect.Width < s.Width || rect.Height < s.Height)) return;
            s.Pending = _inFrame && s.Retained != 0 && partialCodec;
            if (!s.Pending && s.Retained != codec) s.Retained = 0;
            s.Last = Video(codec) ? codec : (ushort)0;
        }
    }

    public const string DvcChannelName = "Microsoft::Windows::RDS::Graphics";

    private const ushort CmdWireToSurface1 = 0x0001;
    private const ushort CmdWireToSurface2 = 0x0002;
    private const ushort CmdDeleteEncodingContext = 0x0003;
    private const ushort CmdSolidFill = 0x0004;
    private const ushort CmdSurfaceToSurface = 0x0005;
    private const ushort CmdSurfaceToCache = 0x0006;
    private const ushort CmdCacheToSurface = 0x0007;
    private const ushort CmdEvictCacheEntry = 0x0008;
    private const ushort CmdCreateSurface = 0x0009;
    private const ushort CmdDeleteSurface = 0x000A;
    private const ushort CmdStartFrame = 0x000B;
    private const ushort CmdEndFrame = 0x000C;
    private const ushort CmdFrameAcknowledge = 0x000D;
    private const ushort CmdResetGraphics = 0x000E;
    private const ushort CmdMapSurfaceToOutput = 0x000F;
    private const ushort CmdCacheImportReply = 0x0011;
    private const ushort CmdCapsAdvertise = 0x0012;
    private const ushort CmdCapsConfirm = 0x0013;
    private const ushort CmdUnused0014 = 0x0014;
    private const ushort CmdMapSurfaceToWindow = 0x0015;
    private const ushort CmdQoeFrameAcknowledge = 0x0016;
    private const ushort CmdMapSurfaceToScaledOutput = 0x0017;
    private const ushort CmdMapSurfaceToScaledWindow = 0x0018;
    private const ushort CmdProtectSurface = 0x0019;
    private const ushort CmdWatermark = 0x001A;
    private const ushort CmdCapsReset = 0x001B;

    private const int RdpgfxHeaderSize = 8;
    private const int ResetGraphicsTotalSize = 340;
    private const int MaxMonitors = 16;
    private const int MaxMetaRegionCount = 4096;
    private const int MaxCacheImportEntries = 40960;
    private const uint QueueDepthUnavailable = 0x00000000u;

    internal readonly record struct AdvertisedCapSet(uint Version, uint DataLength, uint Flags);

    private readonly GfxSurfacePipeline _pipeline;
    private HvRdpQualityMode _qualityMode;
    private ChannelInstance? _active;

    internal bool RequestQuality(HvRdpQualityMode mode)
        => Volatile.Read(ref _active)?.RequestQuality(mode) == true;

    internal sealed record QualityTimer(long Deadline);
    internal QualityTimer? Timer => Volatile.Read(ref _active)?.Timer;
    internal bool IsSwitching => Volatile.Read(ref _active)?.IsSwitching == true;
    internal bool TryExpire(QualityTimer timer, long now)
        => Volatile.Read(ref _active)?.TryExpire(timer, now) == true;
    private readonly Action<uint, bool> _onCapsUpdated;

    public RdpgfxChannel(
        GfxSurfacePipeline pipeline,
        HvRdpQualityMode qualityMode,
        Action<uint> onCapsConfirmed)
        : this(pipeline, qualityMode, (ver, isConfirm) => { if (isConfirm) onCapsConfirmed(ver); })
    {
    }

    public RdpgfxChannel(
        GfxSurfacePipeline pipeline,
        HvRdpQualityMode qualityMode,
        Action<uint, bool> onCapsUpdated)
    {
        _pipeline = pipeline;
        _qualityMode = qualityMode;
        _onCapsUpdated = onCapsUpdated;
    }

    public string ChannelName => DvcChannelName;

    public IDynamicChannelInstance? AcceptChannel(uint dynamicChannelId, Action<ReadOnlySpan<byte>> sendCallback)
    {
        _ = dynamicChannelId;
        return new ChannelInstance(this, sendCallback);
    }

    internal byte[] BuildCapsAdvertisePdu(out List<AdvertisedCapSet> advertised)
        => BuildCapsAdvertisePdu(_qualityMode, _pipeline.CanDecodeH264, _pipeline.CanDecodeHevc, out advertised);

    internal static byte[] BuildCapsAdvertisePdu(HvRdpQualityMode mode, bool canH264, bool canHevc,
        out List<AdvertisedCapSet> advertised)
    {
        bool thinClient = mode == HvRdpQualityMode.FrameRate;
        bool enableAvc = mode != HvRdpQualityMode.Quality && canH264;
        // Windows 26100+ rdpserverbase.dll CheckCodecSupport caps H.264 at 4096x2304 (9,437,184 px) and disables
        // hardware video above that threshold unless HEVC_ENABLE (up to 8192x8192) is advertised on V112+.
        // Advertise HevcEnable in both Balanced and FrameRate modes while keeping AvcMmEnable on V113+ in Balanced.
        bool enableHevc = mode != HvRdpQualityMode.Quality && canHevc;
        bool enableAvcMm = mode == HvRdpQualityMode.Balanced && enableAvc;

        advertised = new List<AdvertisedCapSet>(15)
        {
            // 8.0: Pair ThinClient strictly with hardware H.264 availability (matching V103+ AvcThinClient).
            new(RdpgfxCapVersions.V80, 4u, (thinClient && enableAvc) ? RdpgfxCapsFlags.ThinClient : 0u),
            // 8.1: Always force SMALL_CACHE (and omit AVC420_ENABLED) because Windows 8.1 AVC encoder
            // disconnects on resizes beyond 2048px.
            new(RdpgfxCapVersions.V81, 4u, RdpgfxCapsFlags.SmallCache),
        };

        uint caps10Base = enableAvc ? 0u : RdpgfxCapsFlags.AvcDisabled;
        advertised.Add(new(RdpgfxCapVersions.V100, 4u, caps10Base));
        // 10.1 的固定 16 字节全零通告在实测中仍协商到 AVC444。
        if (enableAvc)
            advertised.Add(new(RdpgfxCapVersions.V101, 16u, 0u));
        advertised.Add(new(RdpgfxCapVersions.V102, 4u, caps10Base));

        uint caps103Plus = caps10Base;
        if (thinClient && enableAvc)
            caps103Plus |= RdpgfxCapsFlags.AvcThinClient;

        advertised.Add(new(RdpgfxCapVersions.V103, 4u, caps103Plus & ~RdpgfxCapsFlags.SmallCache));
        advertised.Add(new(RdpgfxCapVersions.V104, 4u, caps103Plus));
        advertised.Add(new(RdpgfxCapVersions.V105, 4u, caps103Plus));
        advertised.Add(new(RdpgfxCapVersions.V106, 4u, caps103Plus));
        advertised.Add(new(RdpgfxCapVersions.V106Compat, 4u, caps103Plus));
        advertised.Add(new(RdpgfxCapVersions.V107, 4u, caps103Plus));

        ReadOnlySpan<uint> v11List =
        [
            RdpgfxCapVersions.V111,
            RdpgfxCapVersions.V112,
            RdpgfxCapVersions.V113,
            RdpgfxCapVersions.V115,
        ];

        for (int i = 0; i < v11List.Length; i++)
        {
            uint ver = v11List[i];
            uint flags = caps103Plus;
            if (enableHevc && ver >= RdpgfxCapVersions.V112)
                flags |= RdpgfxCapsFlags.HevcEnable;
            if (enableAvcMm && ver >= RdpgfxCapVersions.V113)
                flags |= RdpgfxCapsFlags.AvcMmEnable;

            advertised.Add(new(ver, 4u, flags));
        }

        int totalLen = RdpgfxHeaderSize + 2;
        for (int i = 0; i < advertised.Count; i++)
            totalLen += 8 + (int)advertised[i].DataLength;

        byte[] pdu = new byte[totalLen];
        WriteHeader(pdu, CmdCapsAdvertise, 0, (uint)totalLen);
        BinaryPrimitives.WriteUInt16LittleEndian(pdu.AsSpan(8, 2), (ushort)advertised.Count);

        int pos = 10;
        for (int i = 0; i < advertised.Count; i++)
        {
            AdvertisedCapSet cap = advertised[i];
            BinaryPrimitives.WriteUInt32LittleEndian(pdu.AsSpan(pos, 4), cap.Version);
            BinaryPrimitives.WriteUInt32LittleEndian(pdu.AsSpan(pos + 4, 4), cap.DataLength);
            BinaryPrimitives.WriteUInt32LittleEndian(pdu.AsSpan(pos + 8, 4), cap.Flags);
            pos += 8 + (int)cap.DataLength;
        }

        return pdu;
    }

    private static void WriteHeader(Span<byte> dst, ushort cmdId, ushort flags, uint pduLength)
    {
        BinaryPrimitives.WriteUInt16LittleEndian(dst[0..2], cmdId);
        BinaryPrimitives.WriteUInt16LittleEndian(dst[2..4], flags);
        BinaryPrimitives.WriteUInt32LittleEndian(dst[4..8], pduLength);
    }

    internal sealed class ChannelInstance : IDynamicChannelInstance
    {
        private readonly RdpgfxChannel _owner;
        private readonly Action<ReadOnlySpan<byte>> _send;
        private readonly ZgfxDecompressor _zgfx = new();
        private readonly bool[] _allowedCodecs = new bool[0x0013];

        private List<AdvertisedCapSet> _lastAdvertised = [];
        private bool _capsConfirmed;
        private AvcRollover _rollover;
        private uint _confirmedVersion;
        private uint _confirmedFlags;
        private ulong _frameStartTickMs;

        public ChannelInstance(RdpgfxChannel owner, Action<ReadOnlySpan<byte>> send)
        {
            _owner = owner;
            _send = send;
        }

        private readonly object _negotiation = new();
        private bool _hasFrame;
        private volatile bool _awaitingPaint;
        internal bool IsSwitching => _awaitingPaint || Timer is not null;
        private QualityTimer? _timer;
        private HvRdpQualityMode? _next;
        internal QualityTimer? Timer => Volatile.Read(ref _timer);

        internal bool TryExpire(QualityTimer expected, long now)
        {
            lock (_negotiation)
            {
                if (_owner._active != this || !ReferenceEquals(_timer, expected) || now < expected.Deadline)
                    return false;
                Volatile.Write(ref _timer, null);
                return true;
            }
        }

        internal bool RequestQuality(HvRdpQualityMode mode)
        {
            lock (_negotiation)
            {
                if (_owner._active != this || !_capsConfirmed || _confirmedVersion < RdpgfxCapVersions.V106)
                    return false;
                if (_timer is not null)
                {
                    _next = mode;
                    return true;
                }
                if (_owner._qualityMode == mode) return true;
                if (!_hasFrame && !_awaitingPaint) return false;
                _owner._qualityMode = mode;
                // Retain the old codec table until the peer confirms the replacement.
                Volatile.Write(ref _timer, new QualityTimer(Environment.TickCount64 + 5000));
                _send(_owner.BuildCapsAdvertisePdu(out _lastAdvertised));
                return true;
            }
        }

        public void OnOpen()
        {
            _owner._pipeline.DropAllSurfacesAndCache();
            Volatile.Write(ref _owner._active, this);
            AdvertiseCapabilities();
        }

        public void OnClose()
        {
            lock (_negotiation)
            {
                if (Interlocked.CompareExchange(ref _owner._active, null, this) == this)
                    _owner._pipeline.DropAllSurfacesAndCache();
                _awaitingPaint = false;
                Volatile.Write(ref _timer, null);
                _next = null;
                _capsConfirmed = false;
                _rollover = default;
                Array.Clear(_allowedCodecs);
            }
        }

        public void OnDataReceived(ReadOnlySpan<byte> completePdu)
        {
            if (!_zgfx.TryDecompress(completePdu, out ReadOnlySpan<byte> stream) || stream.IsEmpty)
                throw new HvRdpProtocolException(HvRdpErrorCode.CodecError, "rdpgfx ZGFX bulk decompression failed.");

            lock (_negotiation) ProcessDecompressedStream(stream);
        }

        internal void ProcessDecompressedStream(ReadOnlySpan<byte> stream)
        {
            int offset = 0;
            while (offset < stream.Length)
            {
                if (stream.Length - offset < RdpgfxHeaderSize)
                    throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Truncated RDPGFX_HEADER.");

                ushort cmdId = BinaryPrimitives.ReadUInt16LittleEndian(stream.Slice(offset, 2));
                uint pduLength = BinaryPrimitives.ReadUInt32LittleEndian(stream.Slice(offset + 4, 4));
                if (pduLength < RdpgfxHeaderSize || pduLength > (uint)(stream.Length - offset))
                    throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, $"Invalid RDPGFX_HEADER pduLength {pduLength} for cmdId 0x{cmdId:X4}.");

                ReadOnlySpan<byte> fullPdu = stream.Slice(offset, (int)pduLength);
                ReadOnlySpan<byte> body = fullPdu[RdpgfxHeaderSize..];
                offset += (int)pduLength;

                if (!_capsConfirmed && cmdId is not (CmdCapsConfirm or CmdCapsReset or CmdUnused0014))
                    continue;

                DispatchPdu(cmdId, fullPdu.Length, body);
            }
        }

        private void AdvertiseCapabilities()
        {
            _awaitingPaint = _hasFrame = false;
            Volatile.Write(ref _timer, null);
            _next = null;
            _capsConfirmed = false;
            _rollover = default;
            Array.Clear(_allowedCodecs);
            byte[] pdu = _owner.BuildCapsAdvertisePdu(out _lastAdvertised);
            _send(pdu);
        }

        private void DispatchPdu(ushort cmdId, int fullPduLength, ReadOnlySpan<byte> body)
        {
            switch (cmdId)
            {
                case CmdCapsConfirm:
                    HandleCapsConfirm(body);
                    break;

                case CmdCapsReset:
                    _confirmedVersion = 0u;
                    _confirmedFlags = 0u;
                    _owner._pipeline.DropAllSurfacesAndCache();
                    _owner._onCapsUpdated(0u, false);
                    AdvertiseCapabilities();
                    break;

                case CmdResetGraphics:
                    HandleResetGraphics(fullPduLength, body);
                    break;

                case CmdCreateSurface:
                    HandleCreateSurface(body);
                    break;

                case CmdDeleteSurface:
                    if (body.Length < 2)
                        throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Truncated RDPGFX_DELETE_SURFACE_PDU.");
                    ushort deleted = BinaryPrimitives.ReadUInt16LittleEndian(body[0..2]);
                    _owner._pipeline.DeleteSurface(deleted);
                    _rollover.Deleted(deleted);
                    break;

                case CmdStartFrame:
                    if (body.Length < 8)
                        throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Truncated RDPGFX_START_FRAME_PDU.");
                    _frameStartTickMs = (ulong)Environment.TickCount64;
                    _owner._pipeline.StartFrame(
                        timestamp: BinaryPrimitives.ReadUInt32LittleEndian(body[0..4]),
                        frameId: BinaryPrimitives.ReadUInt32LittleEndian(body[4..8]));
                    _rollover.BeginFrame();
                    break;

                case CmdEndFrame:
                    HandleEndFrame(body);
                    break;

                case CmdWireToSurface1:
                    HandleWireToSurface1(body);
                    break;

                case CmdWireToSurface2:
                    HandleWireToSurface2(body);
                    break;

                case CmdDeleteEncodingContext:
                    if (body.Length < 6)
                        throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Truncated RDPGFX_DELETE_ENCODING_CONTEXT_PDU.");
                    _owner._pipeline.DeleteEncodingContext(BinaryPrimitives.ReadUInt16LittleEndian(body), BinaryPrimitives.ReadUInt32LittleEndian(body[2..]));
                    break;

                case CmdSolidFill:
                    HandleSolidFill(body);
                    break;

                case CmdSurfaceToSurface:
                    HandleSurfaceToSurface(body);
                    break;

                case CmdSurfaceToCache:
                    HandleSurfaceToCache(body);
                    break;

                case CmdCacheToSurface:
                    HandleCacheToSurface(body);
                    break;

                case CmdEvictCacheEntry:
                    if (body.Length < 2)
                        throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Truncated RDPGFX_EVICT_CACHE_ENTRY_PDU.");
                    _owner._pipeline.EvictCacheEntry(BinaryPrimitives.ReadUInt16LittleEndian(body[0..2]));
                    break;

                case CmdCacheImportReply:
                    HandleCacheImportReply(body);
                    break;

                case CmdMapSurfaceToOutput:
                    HandleMapSurfaceToOutput(body);
                    break;

                case CmdMapSurfaceToScaledOutput:
                    HandleMapSurfaceToScaledOutput(body);
                    break;

                case CmdMapSurfaceToWindow:
                    HandleWindowMapping(body, scaled: false);
                    break;

                case CmdMapSurfaceToScaledWindow:
                    HandleWindowMapping(body, scaled: true);
                    break;

                case CmdUnused0014:
                case CmdProtectSurface:
                case CmdWatermark:
                    break;

                default:
                    throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, $"Unsupported RDPGFX cmdId 0x{cmdId:X4}.");
            }
        }

        private void HandleCapsConfirm(ReadOnlySpan<byte> body)
        {
            if (body.Length < 8)
                throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Truncated RDPGFX_CAPS_CONFIRM_PDU.");

            uint version = BinaryPrimitives.ReadUInt32LittleEndian(body[0..4]);
            uint dataLen = BinaryPrimitives.ReadUInt32LittleEndian(body[4..8]);
            if (dataLen > body.Length - 8)
                throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "RDPGFX_CAPS_CONFIRM_PDU capsDataLength exceeds PDU.");

            uint flags = dataLen >= 4 ? BinaryPrimitives.ReadUInt32LittleEndian(body[8..12]) : 0u;

            AdvertisedCapSet? matched = null;
            for (int i = 0; i < _lastAdvertised.Count; i++)
            {
                if (_lastAdvertised[i].Version == version)
                {
                    matched = _lastAdvertised[i];
                    break;
                }
            }

            if (matched is null)
                throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, $"Server confirmed unadvertised RDPGFX version 0x{version:X8}.");

            uint mandatoryMask = matched.Value.Flags & (RdpgfxCapsFlags.SmallCache | RdpgfxCapsFlags.AvcThinClient);
            if (mandatoryMask != 0 && (flags & (RdpgfxCapsFlags.SmallCache | RdpgfxCapsFlags.AvcThinClient)) != mandatoryMask)
                throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, $"Server failed to confirm mandatory RDPGFX flags 0x{mandatoryMask:X8} on version 0x{version:X8}.");

            // A peer can confirm before its restarted encoder has exited the old profile.
            bool avc = AllowsAvc(matched.Value, flags);
            bool switching = _capsConfirmed && _timer is not null;

            Array.Fill(_allowedCodecs, true);
            _allowedCodecs[RdpgfxCodecIds.Avc420] = false;
            _allowedCodecs[RdpgfxCodecIds.Avc444] = false;
            _allowedCodecs[RdpgfxCodecIds.Avc444V2] = false;
            _allowedCodecs[RdpgfxCodecIds.Hevc420] = false;

            _allowedCodecs[RdpgfxCodecIds.Avc420] = avc;
            _allowedCodecs[RdpgfxCodecIds.Avc444] = avc && version >= RdpgfxCapVersions.V100;
            _allowedCodecs[RdpgfxCodecIds.Avc444V2] = avc && version >= RdpgfxCapVersions.V103;

            if (version >= RdpgfxCapVersions.V112 && (flags & matched.Value.Flags & RdpgfxCapsFlags.HevcEnable) != 0)
                _allowedCodecs[RdpgfxCodecIds.Hevc420] = true;

            _rollover.Confirm(switching, _allowedCodecs);
            _confirmedVersion = version;
            _confirmedFlags = flags;
            _capsConfirmed = true;
            _hasFrame = false;
            _awaitingPaint = switching;
            Volatile.Write(ref _timer, null);
            _owner._pipeline.SetConfirmedCaps(version, flags, switching);
            _owner._onCapsUpdated(version, true);
            if (_next is { } queued)
            {
                _next = null;
                RequestQuality(queued);
            }
        }

        internal static bool AllowsAvc(AdvertisedCapSet local, uint confirmed) => local.Version switch
        {
            RdpgfxCapVersions.V81 => (local.Flags & confirmed & RdpgfxCapsFlags.Avc420Enabled) != 0,
            RdpgfxCapVersions.V101 => true, // Offered only with working H.264. No disable flag in this layout.
            >= RdpgfxCapVersions.V100 => ((local.Flags | confirmed) & RdpgfxCapsFlags.AvcDisabled) == 0,
            _ => false
        };

        private void HandleResetGraphics(int fullPduLength, ReadOnlySpan<byte> body)
        {
            if (fullPduLength != ResetGraphicsTotalSize || body.Length < 12)
                throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, $"Invalid RDPGFX_RESET_GRAPHICS_PDU size {fullPduLength} (expected {ResetGraphicsTotalSize}).");

            uint width = BinaryPrimitives.ReadUInt32LittleEndian(body[0..4]);
            uint height = BinaryPrimitives.ReadUInt32LittleEndian(body[4..8]);
            uint monitorCount = BinaryPrimitives.ReadUInt32LittleEndian(body[8..12]);

            if (width == 0 || height == 0 || monitorCount == 0 ||
                width > HvRdpLimits.MaxSurfaceDimension ||
                height > HvRdpLimits.MaxSurfaceDimension ||
                monitorCount > MaxMonitors ||
                body.Length < 12 + (int)(monitorCount * 20u))
            {
                throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Invalid dimensions or monitorCount in RDPGFX_RESET_GRAPHICS_PDU.");
            }

            _rollover = default;
            if (!_owner._pipeline.ResetGraphics((int)width, (int)height, (ulong)Environment.TickCount64))
                throw new HvRdpProtocolException(HvRdpErrorCode.QuotaExceeded, $"ResetGraphics({width}x{height}) exceeded desktop limits.");
        }

        private void HandleCreateSurface(ReadOnlySpan<byte> body)
        {
            if (body.Length < 7)
                throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Truncated RDPGFX_CREATE_SURFACE_PDU.");

            ushort surfaceId = BinaryPrimitives.ReadUInt16LittleEndian(body[0..2]);
            ushort width = BinaryPrimitives.ReadUInt16LittleEndian(body[2..4]);
            ushort height = BinaryPrimitives.ReadUInt16LittleEndian(body[4..6]);
            byte pf = body[6];

            if (width == 0 || height == 0 || width > HvRdpLimits.MaxSurfaceDimension || height > HvRdpLimits.MaxSurfaceDimension)
                throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, $"Invalid surface dimensions {width}x{height}.");
            if (pf is not ((byte)GfxSurfacePixelFormat.Xrgb8888 or (byte)GfxSurfacePixelFormat.Argb8888))
                throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, $"Invalid RDPGFX pixelFormat 0x{pf:X2}.");

            if (!_owner._pipeline.CreateSurface(surfaceId, width, height, (GfxSurfacePixelFormat)pf))
                throw new HvRdpProtocolException(HvRdpErrorCode.QuotaExceeded, $"CreateSurface(id={surfaceId}, {width}x{height}) exceeded surface/VRAM quota.");
            _rollover.Created(surfaceId, width, height, pf);
        }

        private void HandleEndFrame(ReadOnlySpan<byte> body)
        {
            if (body.Length < 4)
                throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Truncated RDPGFX_END_FRAME_PDU.");

            uint frameId = BinaryPrimitives.ReadUInt32LittleEndian(body[0..4]);
            ulong endStart = (ulong)Environment.TickCount64;
            uint totalDecoded = _owner._pipeline.EndFrame(frameId, endStart);
            ulong endFinish = (ulong)Environment.TickCount64;
            _rollover.EndFrame();

            // Send RDPGFX_FRAME_ACKNOWLEDGE_PDU (20 bytes)
            Span<byte> ack = stackalloc byte[20];
            WriteHeader(ack, CmdFrameAcknowledge, 0, 20u);
            BinaryPrimitives.WriteUInt32LittleEndian(ack[8..12], QueueDepthUnavailable);
            BinaryPrimitives.WriteUInt32LittleEndian(ack[12..16], frameId);
            BinaryPrimitives.WriteUInt32LittleEndian(ack[16..20], totalDecoded);
            _send(ack);

            // Send RDPGFX_QOE_FRAME_ACKNOWLEDGE_PDU on RDPGFX 10.0 / 10.2+ (not 10.1 or 8.x)
            if (_confirmedVersion >= RdpgfxCapVersions.V100 && _confirmedVersion != RdpgfxCapVersions.V101)
            {
                ulong diffSe = _frameStartTickMs != 0 && endFinish >= _frameStartTickMs ? (endFinish - _frameStartTickMs) : 0;
                if (diffSe > 65000)
                    diffSe = 0;
                ulong diffEdr = endFinish >= endStart ? Math.Min(65000UL, endFinish - endStart) : 0;

                Span<byte> qoe = stackalloc byte[20];
                WriteHeader(qoe, CmdQoeFrameAcknowledge, 0, 20u);
                BinaryPrimitives.WriteUInt32LittleEndian(qoe[8..12], frameId);
                BinaryPrimitives.WriteUInt32LittleEndian(qoe[12..16], (uint)(_frameStartTickMs % uint.MaxValue));
                BinaryPrimitives.WriteUInt16LittleEndian(qoe[16..18], (ushort)diffSe);
                BinaryPrimitives.WriteUInt16LittleEndian(qoe[18..20], (ushort)diffEdr);
                _send(qoe);
            }
            _awaitingPaint = false;
            _hasFrame = true;
        }

        private void HandleWireToSurface1(ReadOnlySpan<byte> body)
        {
            if (body.Length < 17)
                throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Truncated RDPGFX_WIRE_TO_SURFACE_PDU_1.");

            ushort surfaceId = BinaryPrimitives.ReadUInt16LittleEndian(body[0..2]);
            ushort codecId = BinaryPrimitives.ReadUInt16LittleEndian(body[2..4]);
            byte pf = body[4];
            if (pf is not ((byte)GfxSurfacePixelFormat.Xrgb8888 or (byte)GfxSurfacePixelFormat.Argb8888))
                throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, $"Invalid WireToSurface1 pixelFormat 0x{pf:X2}.");

            bool allowEmptyRect = codecId is RdpgfxCodecIds.Avc420 or RdpgfxCodecIds.Avc444 or RdpgfxCodecIds.Avc444V2 or RdpgfxCodecIds.Hevc420;
            HvRdpRect destRect = ReadRect16(body[5..13], allowEmptyRect);

            uint bitmapDataLength = BinaryPrimitives.ReadUInt32LittleEndian(body[13..17]);
            if (bitmapDataLength > (uint)(body.Length - 17))
                throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "WireToSurface1 bitmapDataLength exceeds PDU.");

            EnsureCodecAllowed(surfaceId, codecId);
            ReadOnlySpan<byte> payload = body.Slice(17, (int)bitmapDataLength);

            switch (codecId)
            {
                case RdpgfxCodecIds.Uncompressed:
                    _owner._pipeline.WireToSurfaceUncompressed(surfaceId, (GfxSurfacePixelFormat)pf, destRect, payload);
                    break;

                case RdpgfxCodecIds.Avc420:
                {
                    HvRdpRect[] rects = ReadH264Metablock(ref payload);
                    _owner._pipeline.WireToSurfaceAvc420(surfaceId, rects, payload);
                    break;
                }

                case RdpgfxCodecIds.Avc444:
                case RdpgfxCodecIds.Avc444V2:
                {
                    ParseAvc444Stream(
                        payload,
                        out byte lc,
                        out HvRdpRect[] rects0,
                        out ReadOnlySpan<byte> stream0,
                        out HvRdpRect[] rects1,
                        out ReadOnlySpan<byte> stream1);
                    _owner._pipeline.WireToSurfaceAvc444(
                        surfaceId,
                        isV2: codecId == RdpgfxCodecIds.Avc444V2,
                        lc,
                        rects0,
                        stream0,
                        rects1,
                        stream1);
                    break;
                }

                case RdpgfxCodecIds.Hevc420:
                {
                    ParseHevc420Stream(payload, _confirmedVersion, out HvRdpRect[] rects, out ReadOnlySpan<byte> annexB);
                    _owner._pipeline.WireToSurfaceHevc420(surfaceId, rects, annexB);
                    break;
                }

                case RdpgfxCodecIds.NsCodec:
                case RdpgfxCodecIds.ClearCodec:
                case RdpgfxCodecIds.CaProgressive:
                case RdpgfxCodecIds.CaProgressiveV2:
                case RdpgfxCodecIds.Planar:
                case RdpgfxCodecIds.CaVideo:
                    _owner._pipeline.WireToSurfaceSoftwareCodec(surfaceId, codecId, (GfxSurfacePixelFormat)pf, destRect, payload);
                    break;

                case RdpgfxCodecIds.Alpha:
                    return;
                default:
                    return;
            }
            _rollover.Decoded(surfaceId, codecId, destRect);
        }

        private void HandleWireToSurface2(ReadOnlySpan<byte> body)
        {
            if (body.Length < 13)
                throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Truncated RDPGFX_WIRE_TO_SURFACE_PDU_2.");

            ushort surfaceId = BinaryPrimitives.ReadUInt16LittleEndian(body[0..2]);
            ushort codecId = BinaryPrimitives.ReadUInt16LittleEndian(body[2..4]);
            byte pf = body[8];
            uint bitmapDataLength = BinaryPrimitives.ReadUInt32LittleEndian(body[9..13]);

            if (pf is not ((byte)GfxSurfacePixelFormat.Xrgb8888 or (byte)GfxSurfacePixelFormat.Argb8888))
                throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, $"Invalid WireToSurface2 pixelFormat 0x{pf:X2}.");
            if (codecId is not (RdpgfxCodecIds.CaProgressive or RdpgfxCodecIds.CaProgressiveV2))
                throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, $"Invalid WireToSurface2 codecId 0x{codecId:X4}.");
            if (bitmapDataLength > (uint)(body.Length - 13))
                throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "WireToSurface2 bitmapDataLength exceeds PDU.");

            EnsureCodecAllowed(surfaceId, codecId);
            ReadOnlySpan<byte> payload = body.Slice(13, (int)bitmapDataLength);
            _owner._pipeline.WireToSurfaceSoftwareCodec(surfaceId, codecId, (GfxSurfacePixelFormat)pf, new HvRdpRect(0, 0, 0, 0), payload, BinaryPrimitives.ReadUInt32LittleEndian(body[4..]));
            _rollover.Decoded(surfaceId, codecId);
        }

        private void HandleSolidFill(ReadOnlySpan<byte> body)
        {
            if (body.Length < 8)
                throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Truncated RDPGFX_SOLID_FILL_PDU.");

            ushort surfaceId = BinaryPrimitives.ReadUInt16LittleEndian(body[0..2]);
            byte b = body[2];
            byte g = body[3];
            byte r = body[4];
            ushort rectCount = BinaryPrimitives.ReadUInt16LittleEndian(body[6..8]);

            if (body.Length < 8 + rectCount * 8)
                throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Truncated fillRects in RDPGFX_SOLID_FILL_PDU.");

            HvRdpRect[] rects = new HvRdpRect[rectCount];
            int pos = 8;
            for (int i = 0; i < rectCount; i++)
            {
                rects[i] = ReadRect16(body.Slice(pos, 8), allowEmpty: false);
                pos += 8;
            }

            _owner._pipeline.SolidFill(surfaceId, b, g, r, rects);
        }

        private void HandleSurfaceToSurface(ReadOnlySpan<byte> body)
        {
            if (body.Length < 14)
                throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Truncated RDPGFX_SURFACE_TO_SURFACE_PDU.");

            ushort srcId = BinaryPrimitives.ReadUInt16LittleEndian(body[0..2]);
            ushort dstId = BinaryPrimitives.ReadUInt16LittleEndian(body[2..4]);
            HvRdpRect srcRect = ReadRect16(body[4..12], allowEmpty: false);
            ushort ptCount = BinaryPrimitives.ReadUInt16LittleEndian(body[12..14]);

            if (body.Length < 14 + ptCount * 4)
                throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Truncated destPts in RDPGFX_SURFACE_TO_SURFACE_PDU.");

            (int X, int Y)[] pts = new (int X, int Y)[ptCount];
            int pos = 14;
            for (int i = 0; i < ptCount; i++)
            {
                pts[i] = (
                    BinaryPrimitives.ReadUInt16LittleEndian(body.Slice(pos, 2)),
                    BinaryPrimitives.ReadUInt16LittleEndian(body.Slice(pos + 2, 2)));
                pos += 4;
            }

            _owner._pipeline.SurfaceToSurface(srcId, dstId, srcRect, pts);
        }

        private void HandleSurfaceToCache(ReadOnlySpan<byte> body)
        {
            if (body.Length < 20)
                throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Truncated RDPGFX_SURFACE_TO_CACHE_PDU.");

            ushort surfaceId = BinaryPrimitives.ReadUInt16LittleEndian(body[0..2]);
            ulong cacheKey = BinaryPrimitives.ReadUInt64LittleEndian(body[2..10]);
            ushort cacheSlot = BinaryPrimitives.ReadUInt16LittleEndian(body[10..12]);
            HvRdpRect srcRect = ReadRect16(body[12..20], allowEmpty: false);

            if (!_owner._pipeline.SurfaceToCache(surfaceId, cacheKey, cacheSlot, srcRect))
                throw new HvRdpProtocolException(HvRdpErrorCode.QuotaExceeded, $"SurfaceToCache(slot={cacheSlot}) exceeded bitmap cache quota.");
        }

        private void HandleCacheToSurface(ReadOnlySpan<byte> body)
        {
            if (body.Length < 6)
                throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Truncated RDPGFX_CACHE_TO_SURFACE_PDU.");

            ushort cacheSlot = BinaryPrimitives.ReadUInt16LittleEndian(body[0..2]);
            ushort surfaceId = BinaryPrimitives.ReadUInt16LittleEndian(body[2..4]);
            ushort ptCount = BinaryPrimitives.ReadUInt16LittleEndian(body[4..6]);

            if (body.Length < 6 + ptCount * 4)
                throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Truncated destPts in RDPGFX_CACHE_TO_SURFACE_PDU.");

            (int X, int Y)[] pts = new (int X, int Y)[ptCount];
            int pos = 6;
            for (int i = 0; i < ptCount; i++)
            {
                pts[i] = (
                    BinaryPrimitives.ReadUInt16LittleEndian(body.Slice(pos, 2)),
                    BinaryPrimitives.ReadUInt16LittleEndian(body.Slice(pos + 2, 2)));
                pos += 4;
            }

            _owner._pipeline.CacheToSurface(cacheSlot, surfaceId, pts);
        }

        private static void HandleCacheImportReply(ReadOnlySpan<byte> body)
        {
            if (body.Length < 2)
                throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Truncated RDPGFX_CACHE_IMPORT_REPLY_PDU.");

            ushort count = BinaryPrimitives.ReadUInt16LittleEndian(body[0..2]);
            if (count > MaxCacheImportEntries || body.Length < 2 + count * 2)
                throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Invalid importedEntriesCount in RDPGFX_CACHE_IMPORT_REPLY_PDU.");
        }

        private void HandleMapSurfaceToOutput(ReadOnlySpan<byte> body)
        {
            if (body.Length < 12)
                throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Truncated RDPGFX_MAP_SURFACE_TO_OUTPUT_PDU.");

            ushort surfaceId = BinaryPrimitives.ReadUInt16LittleEndian(body[0..2]);
            uint originX = BinaryPrimitives.ReadUInt32LittleEndian(body[4..8]);
            uint originY = BinaryPrimitives.ReadUInt32LittleEndian(body[8..12]);

            if (originX > HvRdpLimits.MaxSurfaceDimension || originY > HvRdpLimits.MaxSurfaceDimension)
                throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "MapSurfaceToOutput origin exceeds maximum surface size.");

            _owner._pipeline.MapSurfaceToOutput(surfaceId, (int)originX, (int)originY, (ulong)Environment.TickCount64);
        }

        private void HandleMapSurfaceToScaledOutput(ReadOnlySpan<byte> body)
        {
            if (body.Length < 20)
                throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Truncated RDPGFX_MAP_SURFACE_TO_SCALED_OUTPUT_PDU.");

            ushort surfaceId = BinaryPrimitives.ReadUInt16LittleEndian(body[0..2]);
            uint originX = BinaryPrimitives.ReadUInt32LittleEndian(body[4..8]);
            uint originY = BinaryPrimitives.ReadUInt32LittleEndian(body[8..12]);
            uint targetW = BinaryPrimitives.ReadUInt32LittleEndian(body[12..16]);
            uint targetH = BinaryPrimitives.ReadUInt32LittleEndian(body[16..20]);

            if (originX > HvRdpLimits.MaxSurfaceDimension || originY > HvRdpLimits.MaxSurfaceDimension ||
                targetW == 0 || targetH == 0 || (ulong)targetW * targetH > HvRdpLimits.MaxFrameBufferBytes / 4 ||
                targetW > HvRdpLimits.MaxSurfaceDimension || targetH > HvRdpLimits.MaxSurfaceDimension)
            {
                throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "MapSurfaceToScaledOutput bounds exceed maximum surface size.");
            }

            _owner._pipeline.MapSurfaceToScaledOutput(surfaceId, (int)originX, (int)originY,
                (int)targetW, (int)targetH, (ulong)Environment.TickCount64);
        }

        private void HandleWindowMapping(ReadOnlySpan<byte> body, bool scaled)
        {
            if (body.Length < (scaled ? 26 : 18))
                throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Truncated graphics window mapping.");

            ushort id = BinaryPrimitives.ReadUInt16LittleEndian(body);
            ulong window = BinaryPrimitives.ReadUInt64LittleEndian(body[2..]);
            uint mappedW = BinaryPrimitives.ReadUInt32LittleEndian(body[10..]);
            uint mappedH = BinaryPrimitives.ReadUInt32LittleEndian(body[14..]);
            uint targetW = scaled ? BinaryPrimitives.ReadUInt32LittleEndian(body[18..]) : mappedW;
            uint targetH = scaled ? BinaryPrimitives.ReadUInt32LittleEndian(body[22..]) : mappedH;
            if (mappedW == 0 || mappedH == 0 || targetW == 0 || targetH == 0 ||
                mappedW > HvRdpLimits.MaxSurfaceDimension || mappedH > HvRdpLimits.MaxSurfaceDimension ||
                targetW > HvRdpLimits.MaxSurfaceDimension || targetH > HvRdpLimits.MaxSurfaceDimension ||
                (ulong)targetW * targetH > HvRdpLimits.MaxFrameBufferBytes / 4)
                throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Invalid graphics window dimensions.");

            _owner._pipeline.MapSurfaceToScaledWindow(id, window, (int)mappedW, (int)mappedH,
                (int)targetW, (int)targetH, (ulong)Environment.TickCount64);
        }

        private void EnsureCodecAllowed(ushort surfaceId, ushort codecId)
        {
            if (codecId >= _allowedCodecs.Length || (!_allowedCodecs[codecId] && !_rollover.Allows(surfaceId, codecId)))
                throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, $"RDPGFX codecId 0x{codecId:X4} is not allowed under negotiated caps 0x{_confirmedVersion:X8} (flags=0x{_confirmedFlags:X8}).");
        }

        private static HvRdpRect ReadRect16(ReadOnlySpan<byte> s, bool allowEmpty)
        {
            ushort l = BinaryPrimitives.ReadUInt16LittleEndian(s[0..2]);
            ushort t = BinaryPrimitives.ReadUInt16LittleEndian(s[2..4]);
            ushort r = BinaryPrimitives.ReadUInt16LittleEndian(s[4..6]);
            ushort b = BinaryPrimitives.ReadUInt16LittleEndian(s[6..8]);

            if (allowEmpty)
            {
                if (r < l || b < t)
                    throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, $"Inverted RDPGFX RECTANGLE_16 [{l},{t},{r},{b}].");
            }
            else
            {
                if (r <= l || b <= t)
                    throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, $"Empty or inverted RDPGFX RECTANGLE_16 [{l},{t},{r},{b}].");
            }

            return new HvRdpRect(l, t, r, b);
        }

        internal static HvRdpRect[] ReadH264Metablock(ref ReadOnlySpan<byte> span)
        {
            if (span.Length < 4)
                throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Truncated RDPGFX_H264_METABLOCK.");

            uint numRects = BinaryPrimitives.ReadUInt32LittleEndian(span[0..4]);
            if (numRects > MaxMetaRegionCount)
                throw new HvRdpProtocolException(HvRdpErrorCode.QuotaExceeded, $"RDPGFX_H264_METABLOCK numRegionRects {numRects} exceeds {MaxMetaRegionCount}.");

            long metaBytes = 4L + (long)numRects * 10L; // 8 bytes RECTANGLE_16 + 2 bytes QUANT_QUALITY
            if (span.Length < metaBytes)
                throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Truncated regionRects/quantQualityVals in RDPGFX_H264_METABLOCK.");

            HvRdpRect[] rects = new HvRdpRect[numRects];
            int pos = 4;
            for (int i = 0; i < (int)numRects; i++)
            {
                rects[i] = ReadRect16(span.Slice(pos, 8), allowEmpty: false);
                pos += 8;
            }

            // Advance past quantQualityVals (2 bytes * numRects)
            span = span[(int)metaBytes..];
            return rects;
        }

        internal static void ParseAvc444Stream(
            ReadOnlySpan<byte> payload,
            out byte lc,
            out HvRdpRect[] rects0,
            out ReadOnlySpan<byte> stream0,
            out HvRdpRect[] rects1,
            out ReadOnlySpan<byte> stream1)
        {
            if (payload.Length < 4)
                throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Truncated RDPGFX_AVC444_BITMAP_STREAM header.");

            uint tmp = BinaryPrimitives.ReadUInt32LittleEndian(payload[0..4]);
            uint cbBitstream1 = tmp & 0x3FFFFFFFu;
            lc = (byte)((tmp >> 30) & 0x03u);
            if (lc == 3)
                throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Invalid LC=3 in RDPGFX_AVC444_BITMAP_STREAM.");

            ReadOnlySpan<byte> cursor = payload[4..];
            int lenBeforeMeta0 = cursor.Length;
            rects0 = ReadH264Metablock(ref cursor);
            int meta0Bytes = lenBeforeMeta0 - cursor.Length;

            if (lc == 0)
            {
                if (cbBitstream1 < (uint)meta0Bytes)
                    throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "cbAvc420EncodedBitstream1 smaller than stream[0] metablock.");

                int annexB0Len = (int)(cbBitstream1 - (uint)meta0Bytes);
                if (cursor.Length < annexB0Len)
                    throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "cbAvc420EncodedBitstream1 exceeds AVC444 payload.");

                stream0 = cursor[..annexB0Len];
                ReadOnlySpan<byte> cursor1 = cursor[annexB0Len..];
                rects1 = ReadH264Metablock(ref cursor1);
                stream1 = cursor1;
            }
            else
            {
                stream0 = cursor;
                rects1 = [];
                stream1 = default;
            }
        }

        internal static void ParseHevc420Stream(
            ReadOnlySpan<byte> payload,
            uint negotiatedVersion,
            out HvRdpRect[] rects,
            out ReadOnlySpan<byte> annexB)
        {
            ReadOnlySpan<byte> cursor = payload;
            rects = ReadH264Metablock(ref cursor);

            if (cursor.Length < 4)
                throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Truncated HEVC420 cbNalSizes.");

            uint cbNalSizes = BinaryPrimitives.ReadUInt32LittleEndian(cursor[0..4]);
            if (cbNalSizes == 0 || cbNalSizes > 2048 || (cbNalSizes & 3u) != 0 || cursor.Length < 4 + (int)cbNalSizes)
                throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, $"Invalid HEVC420 NAL size table length {cbNalSizes}.");

            long sumNalBytes = 0;
            int nalCount = (int)(cbNalSizes / 4u);
            int pos = 4;
            for (int i = 0; i < nalCount; i++)
            {
                sumNalBytes += BinaryPrimitives.ReadUInt32LittleEndian(cursor.Slice(pos, 4));
                pos += 4;
            }

            cursor = cursor[pos..];
            if (negotiatedVersion is RdpgfxCapVersions.V113 or RdpgfxCapVersions.V115)
            {
                if (cursor.Length < 1)
                    throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Missing HEVC420 frameAttributes byte on RDPGFX 11.3/11.5.");
                cursor = cursor[1..];
            }

            if (sumNalBytes != cursor.Length)
                throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, $"HEVC420 NAL table sum ({sumNalBytes}) mismatches Annex-B payload ({cursor.Length}).");

            annexB = cursor;
        }
    }
}

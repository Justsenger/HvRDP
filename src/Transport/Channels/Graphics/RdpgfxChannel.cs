using System.Buffers.Binary;
using HvRDP.Graphics;

namespace HvRDP.Channels;

/// <summary>
/// Remote Desktop Protocol: Graphics Pipeline Extension client channel over DVC
/// <c>"Microsoft::Windows::RDS::Graphics"</c>, supporting versions <c>8.0</c> through <c>11.5</c>,
/// per-message ZGFX decompression, multi-PDU batching, capability negotiation across <see cref="HvRdpQualityMode"/>,
/// <c>AVC420</c>/<c>AVC444</c>/<c>AVC444v2</c>/<c>HEVC420</c> metablock parsing, and frame acknowledgments.
/// </summary>
internal sealed partial class RdpgfxChannel : ISingleInstanceChannel
{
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
    private readonly HvRdpQualityMode _qualityMode;
    private ChannelInstance? _active;
    private readonly Action<uint, bool> _onCapsUpdated;
    private readonly Action<int, int>? _onGraphicsReset;
    private readonly IHvRdpDiagnosticSink? _diagnostics;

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
        Action<uint, bool> onCapsUpdated,
        Action<int, int>? onGraphicsReset = null,
        IHvRdpDiagnosticSink? diagnostics = null)
    {
        _pipeline = pipeline;
        _qualityMode = qualityMode;
        _onCapsUpdated = onCapsUpdated;
        _onGraphicsReset = onGraphicsReset;
        _diagnostics = diagnostics;
    }

    public string ChannelName => DvcChannelName;

    public IDynamicChannelInstance? AcceptChannel(uint dynamicChannelId, Action<ReadOnlySpan<byte>> sendCallback)
    {
        _ = dynamicChannelId;
        return new ChannelInstance(this, sendCallback);
    }

    private readonly record struct OfferSnapshot(HvRdpQualityMode Mode, bool H264, bool Hevc);

    private OfferSnapshot CaptureOffer() => _qualityMode == HvRdpQualityMode.Quality
        ? new(_qualityMode, false, false)
        : new(_qualityMode, _pipeline.CanDecodeH264, _pipeline.CanDecodeHevc);

    internal byte[] BuildCapsAdvertisePdu(out List<AdvertisedCapSet> advertised)
    {
        // Freeze both eligibility decisions before building any version of this offer.
        OfferSnapshot offer = CaptureOffer();
        return BuildCapsAdvertisePdu(offer.Mode, offer.H264, offer.Hevc, out advertised);
    }

    internal static byte[] BuildCapsAdvertisePdu(HvRdpQualityMode mode, bool canH264, bool canHevc,
        out List<AdvertisedCapSet> advertised)
    {
        bool thinClient = mode == HvRdpQualityMode.FrameRate;
        bool enableAvc = mode != HvRdpQualityMode.Quality && canH264;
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
}

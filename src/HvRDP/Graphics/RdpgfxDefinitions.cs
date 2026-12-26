using HvRDP.Codecs;
using HvRDP.Memory;
using static HvRDP.Graphics.D3D11ComInterop;

namespace HvRDP.Graphics;

internal static class RdpgfxCapsFlags
{
    public const uint ThinClient = 0x00000001u;
    public const uint SmallCache = 0x00000002u;
    public const uint Avc420Enabled = 0x00000010u;
    public const uint AvcDisabled = 0x00000020u;
    public const uint AvcThinClient = 0x00000040u;
    public const uint ScaledMapDisable = 0x00000080u;
    public const uint ScpDisable = 0x00000100u;
    public const uint HevcEnable = 0x00000400u;
    public const uint AvcMmEnable = 0x00000800u;
    public const uint HevcI444 = 0x00002000u;
}

internal static class RdpgfxCapVersions
{
    public const uint V80 = 0x00080004u;
    public const uint V81 = 0x00080105u;
    public const uint V100 = 0x000A0002u;
    public const uint V101 = 0x000A0100u;
    public const uint V102 = 0x000A0200u;
    public const uint V103 = 0x000A0301u;
    public const uint V104 = 0x000A0400u;
    public const uint V105 = 0x000A0502u;
    public const uint V106 = 0x000A0600u;
    public const uint V106Compat = 0x000A0601u;
    public const uint V107 = 0x000A0701u;
    public const uint V111 = 0x000B0101u;
    public const uint V112 = 0x000B0200u;
    public const uint V113 = 0x000B0300u;
    public const uint V115 = 0x000B0500u;
}

internal static class RdpgfxCodecIds
{
    public const ushort Uncompressed = 0x0000;
    public const ushort NsCodec = 0x0001;
    public const ushort CaVideo = 0x0003;
    public const ushort ClearCodec = 0x0008;
    public const ushort CaProgressive = 0x0009;
    public const ushort Planar = 0x000A;
    public const ushort Avc420 = 0x000B;
    public const ushort Alpha = 0x000C;
    public const ushort CaProgressiveV2 = 0x000D;
    public const ushort Avc444 = 0x000E;
    public const ushort Avc444V2 = 0x000F;
    public const ushort Hevc420 = 0x0010;
}

internal static class RdpgfxObservedCodecBits
{
    public const uint Uncompressed = 0x01u;
    public const uint ClearCodec = 0x02u;
    public const uint Progressive = 0x04u;
    public const uint Planar = 0x08u;
    public const uint CaVideo = 0x10u;
    public const uint Avc420 = 0x20u;
    public const uint Avc444 = 0x40u;
    public const uint Hevc420 = 0x80u;
    public const uint NsCodec = 0x100u;
}

internal enum GfxSurfacePixelFormat : byte
{
    Xrgb8888 = 0x20,
    Argb8888 = 0x21,
}

/// <summary>
/// Pluggable software codec provider for <c>rdpgfx</c> CPU-decoded codecs.
/// </summary>
internal interface IGfxSoftwareCodecProvider : IDisposable
{
    void ResetCodecs(bool resetClearCodec);
    void CreateSurfaceContext(ushort surfaceId, int width, int height);
    void DeleteSurfaceContext(ushort surfaceId);
    void DeleteEncodingContext(ushort surfaceId, uint contextId);
    bool ClearCodecNeedsExistingPixels(ReadOnlySpan<byte> data, int cmdWidth, int cmdHeight, HvRdpRect clampedDest);

    bool TryDecodeClearCodec(
        ReadOnlySpan<byte> data,
        int cmdWidth,
        int cmdHeight,
        Span<byte> surfaceMirror,
        int surfaceStride,
        GfxSurfacePixelFormat surfaceFormat,
        int destX,
        int destY,
        int surfaceWidth,
        int surfaceHeight);

    bool TryDecodePlanar(
        ReadOnlySpan<byte> data,
        int cmdWidth,
        int cmdHeight,
        Span<byte> surfaceMirror,
        int surfaceStride,
        GfxSurfacePixelFormat surfaceFormat,
        HvRdpRect clampedDest);

    bool TryDecodeProgressive(
        ushort surfaceId,
        uint frameId,
        bool isV2,
        ReadOnlySpan<byte> data,
        Span<byte> surfaceMirror,
        int surfaceStride,
        GfxSurfacePixelFormat surfaceFormat,
        int surfaceWidth,
        int surfaceHeight,
        int destX,
        int destY,
        Region16 invalidRegion, uint contextId = 0);

    bool TryDecodeRemoteFx(
        ReadOnlySpan<byte> data,
        Span<byte> surfaceMirror,
        int surfaceStride,
        GfxSurfacePixelFormat surfaceFormat,
        int surfaceWidth,
        int surfaceHeight,
        int destX,
        int destY,
        Region16 invalidRegion);
}

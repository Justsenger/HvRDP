using HvRDP.Codecs;

namespace HvRDP.Graphics;

/// <summary>
/// Pluggable software codec provider for <c>rdpgfx</c> CPU-decoded codecs.
/// </summary>
internal interface IGfxSoftwareCodecProvider : IDisposable
{
    bool LastProgressiveWasUpgradeOnly => false;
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

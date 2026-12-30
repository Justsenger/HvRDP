using HvRDP.Graphics;

namespace HvRDP.Codecs;

/// <summary>
/// Combines <see cref="ClearCodecDecoder"/>, <see cref="PlanarDecoder"/>,
/// <see cref="ProgressiveDecoder"/>, and <see cref="RemoteFxDecoder"/> behind <see cref="IGfxSoftwareCodecProvider"/>
/// for <c>rdpgfx</c> hybrid D3D11 + CPU-mirror composition.
/// </summary>
internal sealed class GfxSoftwareCodecProvider : IGfxSoftwareCodecProvider
{
    private readonly ClearCodecDecoder _clear = new();
    private readonly PlanarDecoder _planar = new();
    private readonly ProgressiveDecoder _progressive = new();
    private readonly RemoteFxDecoder _rfx = new();

    internal ProgressiveDecoder Progressive => _progressive;
    internal int ProgressiveContexts => _progressive.ContextCount;
    public bool LastProgressiveWasUpgradeOnly => _progressive.LastFrameWasUpgradeOnly;

    public void ResetCodecs(bool resetClearCodec)
    {
        if (resetClearCodec)
            _clear.Reset();
        _progressive.Reset();
        _rfx.Reset();
    }

    public void CreateSurfaceContext(ushort surfaceId, int width, int height)
    {
        _progressive.CreateSurfaceContext(surfaceId, width, height);
    }

    public void DeleteSurfaceContext(ushort surfaceId)
    {
        _progressive.DeleteSurfaceContext(surfaceId);
    }

    public void DeleteEncodingContext(ushort surfaceId, uint contextId) =>
        _progressive.DeleteEncodingContext(surfaceId, contextId);

    public bool ClearCodecNeedsExistingPixels(ReadOnlySpan<byte> data, int cmdWidth, int cmdHeight, HvRdpRect clampedDest)
    {
        return ClearCodecDecoder.NeedsExistingPixels(data, cmdWidth, cmdHeight, clampedDest);
    }

    public bool TryDecodeClearCodec(
        ReadOnlySpan<byte> data,
        int cmdWidth,
        int cmdHeight,
        Span<byte> surfaceMirror,
        int surfaceStride,
        GfxSurfacePixelFormat surfaceFormat,
        int destX,
        int destY,
        int surfaceWidth,
        int surfaceHeight)
    {
        return _clear.TryDecompress(
            data,
            cmdWidth,
            cmdHeight,
            surfaceMirror,
            surfaceStride,
            dstHasAlpha: surfaceFormat == GfxSurfacePixelFormat.Argb8888,
            destX,
            destY,
            surfaceWidth,
            surfaceHeight);
    }

    public bool TryDecodePlanar(
        ReadOnlySpan<byte> data,
        int cmdWidth,
        int cmdHeight,
        Span<byte> surfaceMirror,
        int surfaceStride,
        GfxSurfacePixelFormat surfaceFormat,
        HvRdpRect clampedDest)
    {
        // Note: matching gfx_d3d11.c:2134-2137, rdpgfx Planar passes (clampedDest.Width, clampedDest.Height)
        // as (nDstWidth, nDstHeight)? Wait: let's check planar_decompress(nXDst, nYDst, nDstWidth, nDstHeight)!
        // In planar.c:838-854: nDstWidth and nDstHeight are the WHOLE destination surface bounds (or nXDst + rectW, nYDst + rectH)!
        // Passing (clampedDest.Right, clampedDest.Bottom) clamps exact output to [clampedDest.Left..Right, clampedDest.Top..Bottom]!
        return _planar.TryDecompress(
            data,
            cmdWidth,
            cmdHeight,
            surfaceMirror,
            surfaceStride,
            clampedDest.Left,
            clampedDest.Top,
            clampedDest.Right,
            clampedDest.Bottom,
            dstHasAlpha: surfaceFormat == GfxSurfacePixelFormat.Argb8888,
            flipVertical: false);
    }

    public bool TryDecodeProgressive(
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
        Region16 invalidRegion, uint contextId = 0)
    {
        _ = isV2;
        return _progressive.TryDecompress(
            surfaceId,
            frameId,
            data,
            surfaceMirror,
            surfaceStride,
            dstHasAlpha: surfaceFormat == GfxSurfacePixelFormat.Argb8888,
            surfaceWidth,
            surfaceHeight,
            destX,
            destY,
            invalidRegion, contextId);
    }

    public bool TryDecodeRemoteFx(
        ReadOnlySpan<byte> data,
        Span<byte> surfaceMirror,
        int surfaceStride,
        GfxSurfacePixelFormat surfaceFormat,
        int surfaceWidth,
        int surfaceHeight,
        int destX,
        int destY,
        Region16 invalidRegion)
    {
        return _rfx.TryDecode(
            data,
            surfaceMirror,
            surfaceStride,
            dstHasAlpha: surfaceFormat == GfxSurfacePixelFormat.Argb8888,
            surfaceWidth,
            surfaceHeight,
            destX,
            destY,
            invalidRegion);
    }

    public void Dispose()
    {
        _progressive.Dispose();
        _clear.Reset();
        _rfx.Reset();
    }
}

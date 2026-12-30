using System.Buffers;
using HvRDP.Codecs;

namespace HvRDP.Graphics;

internal sealed partial class GfxSurfacePipeline
{
    public bool ResetGraphics(int width, int height, ulong nowMs)
    {
        if (!SurfaceStore.IsValidSurfaceSize(width, height))
            return false;

        lock (_lock)
        {
            if (_disposed)
                return false;

            _store.FreeAllSurfacesLocked();
            _activeHevc = false;
            _store.SetOutput(width, height);
            _inFrame = false;
            _frameHasNewContent = false;
            _frameHasProgressiveUpgrade = false;
            _publisher.BeginResize(nowMs, _totalFramesDecoded);

            // RESETGRAPHICS replaces surfaces. The next ClearCodec band can still
            // reference slots numbered from the preceding desktop.
            _softwareCodecs?.ResetCodecs(resetClearCodec: false);
            return true;
        }
    }

    public bool CreateSurface(ushort surfaceId, int width, int height, GfxSurfacePixelFormat pixelFormat) =>
        _store.CreateSurface(surfaceId, width, height, pixelFormat);

    internal void DeleteEncodingContext(ushort surfaceId, uint contextId) =>
        _store.DeleteEncodingContext(surfaceId, contextId);

    public void DeleteSurface(ushort surfaceId) => _store.DeleteSurface(surfaceId);

    public bool SurfaceToCache(ushort surfaceId, ulong cacheKey, ushort cacheSlot, HvRdpRect srcRect) =>
        _store.SurfaceToCache(surfaceId, cacheKey, cacheSlot, srcRect);

    public void CacheToSurface(ushort cacheSlot, ushort surfaceId, ReadOnlySpan<(int X, int Y)> destPoints)
    {
        if (destPoints.IsEmpty) return;
        lock (_lock)
        {
            if (_disposed) return;
            _frameHasNewContent = true;
            _store.CacheToSurface(cacheSlot, surfaceId, destPoints, deferUpload: _inFrame);
        }
    }

    public void EvictCacheEntry(ushort cacheSlot) => _store.EvictCacheEntry(cacheSlot);

    public void MapSurfaceToOutput(ushort id, int x, int y, ulong nowMs) =>
        MapSurface(id, null, x, y, 0, 0, 0, 0, nowMs);

    public void MapSurfaceToScaledOutput(ushort id, int x, int y, int width, int height, ulong nowMs) =>
        MapSurface(id, null, x, y, 0, 0, width, height, nowMs);

    public void MapSurfaceToScaledWindow(ushort id, ulong windowId, int sourceW, int sourceH,
        int targetW, int targetH, ulong nowMs) =>
        MapSurface(id, windowId, 0, 0, sourceW, sourceH, targetW, targetH, nowMs);

    private void MapSurface(ushort id, ulong? window, int x, int y, int sourceW, int sourceH,
        int targetW, int targetH, ulong nowMs)
    {
        Action[]? callbacks = null;
        bool wakeCpu = false;
        (int W, int H)? dims = null;
        lock (_lock)
        {
            if (_disposed || _store.FindSurfaceLocked(id) is not { } s)
                return;

            bool first = !_store.HasMappedSurface;
            _store.MapLocked(s, window, x, y, sourceW, sourceH, targetW, targetH);
            if (first) _publisher.OnFirstMapping(nowMs);
            if (s.HasContent && !_inFrame)
                _publisher.PublishOutputLocked(nowMs, out callbacks, out wakeCpu, out dims);
        }

        _publisher.Notify(callbacks, wakeCpu, dims);
    }

    public void StartFrame(uint timestamp, uint frameId)
    {
        _ = timestamp;
        lock (_lock)
        {
            _backend.FlushUploadsLocked();
            _inFrame = true;
            _activeFrameId = frameId;
            _frameHasNewContent = false;
            _frameHasProgressiveUpgrade = false;
        }
    }

    public uint EndFrame(uint frameId, ulong nowMs)
    {
        _ = frameId;
        Action[]? gpuCallbacks = null;
        bool wakeCpu = false;
        (int W, int H)? gpuDims = null;
        uint totalDecoded;

        lock (_lock)
        {
            _backend.FlushUploadsLocked();
            _inFrame = false;
            bool isRefinementOnly = !_frameHasNewContent && _frameHasProgressiveUpgrade;
            _frameHasNewContent = false;
            _frameHasProgressiveUpgrade = false;
            totalDecoded = ++_totalFramesDecoded;
            if (!_disposed)
                _publisher.PublishOutputLocked(nowMs, out gpuCallbacks, out wakeCpu, out gpuDims, isRefinementOnly);
        }

        _publisher.Notify(gpuCallbacks, wakeCpu, gpuDims);
        return totalDecoded;
    }

    public void SolidFill(ushort surfaceId, byte b, byte g, byte r, ReadOnlySpan<HvRdpRect> rects)
    {
        if (rects.IsEmpty)
            return;

        lock (_lock)
        {
            if (_disposed)
                return;

            GfxSurface? s = _store.FindSurfaceLocked(surfaceId);
            if (s is null)
                return;

            _frameHasNewContent = true;
            uint packed = 0xFF000000u | ((uint)r << 16) | ((uint)g << 8) | b;

            if (_backend.IsHardwareD3D11 && (s.CpuMirror is null || s.GpuAheadValid))
            {
                _backend.FlushUploadsLocked();
                _backend.Fill(s, packed, rects);
            }
            else if (s.CpuMirror is not null)
            {
                for (int i = 0; i < rects.Length; i++)
                {
                    if (!CheckedRect.TryClamp(rects[i].Left, rects[i].Top, rects[i].Right, rects[i].Bottom, s.Width, s.Height, out HvRdpRect cr))
                        continue;

                    for (int y = cr.Top; y < cr.Bottom; y++)
                    {
                        Span<uint> row = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(
                            s.CpuMirror.AsSpan(y * s.CpuStride + cr.Left * 4, cr.Width * 4));
                        row.Fill(packed);
                    }
                    if (_backend.IsHardwareD3D11)
                        _backend.UploadCpuRectLocked(s, cr, _inFrame);
                    s.RecordDirty(cr);
                }
            }
        }
    }

    public void SurfaceToSurface(ushort srcSurfaceId, ushort dstSurfaceId, HvRdpRect srcRect, ReadOnlySpan<(int X, int Y)> destPoints)
    {
        if (srcRect.IsEmpty || destPoints.IsEmpty)
            return;

        lock (_lock)
        {
            if (_disposed)
                return;

            GfxSurface? src = _store.FindSurfaceLocked(srcSurfaceId);
            GfxSurface? dst = _store.FindSurfaceLocked(dstSurfaceId);
            if (src is null || dst is null)
                return;

            if (!CheckedRect.TryClamp(srcRect.Left, srcRect.Top, srcRect.Right, srcRect.Bottom, src.Width, src.Height, out HvRdpRect clampedSrc))
                return;

            if (!dst.HasContent && !dst.HasCopyDestination(destPoints)) return;
            _frameHasNewContent = true;
            bool same = ReferenceEquals(src, dst);
            bool overlap = false;
            if (same)
            {
                foreach (var (dx, dy) in destPoints)
                {
                    if ((uint)dx >= (uint)dst.Width || (uint)dy >= (uint)dst.Height)
                        continue;
                    if (clampedSrc.Intersects(new(dx, dy, dx + clampedSrc.Width, dy + clampedSrc.Height)))
                    {
                        overlap = true;
                        break;
                    }
                }
            }

            if (_backend.IsHardwareD3D11 &&
                (src.CpuMirror is null || src.GpuAheadValid || !_backend.CanWriteMirrorLocked(dst)))
            {
                _backend.FlushUploadsLocked();
                if (_backend.TryCopy(src, dst, clampedSrc, destPoints, overlap))
                    return;
                // The GPU scratch allocation failed. TryCopy synchronized the source.
            }

            if (src.CpuMirror is null || dst.CpuMirror is null) return;
            int stride = src.CpuStride;
            ReadOnlySpan<byte> pixels = src.CpuMirror.AsSpan(clampedSrc.Top * stride + clampedSrc.Left * 4);
            byte[]? snapshot = null;
            try
            {
                // All destinations see the original pixels, even if an earlier
                // destination overwrites the source of a later one.
                if (overlap || (same && destPoints.Length > 1))
                {
                    int scratchStride = clampedSrc.Width * 4;
                    snapshot = ArrayPool<byte>.Shared.Rent(scratchStride * clampedSrc.Height);
                    D3D11Backend.CopyPixelRows(pixels, stride, snapshot, scratchStride, clampedSrc.Width, clampedSrc.Height);
                    pixels = snapshot;
                    stride = scratchStride;
                }

                bool opaque = src.CpuMirrorNeedsAlphaFix || src.PixelFormat != dst.PixelFormat &&
                    (src.PixelFormat == GfxSurfacePixelFormat.Xrgb8888 || dst.PixelFormat == GfxSurfacePixelFormat.Xrgb8888);
                foreach (var (dx, dy) in destPoints)
                {
                    if ((uint)dx >= (uint)dst.Width || (uint)dy >= (uint)dst.Height)
                        continue;
                    int cw = Math.Min(clampedSrc.Width, dst.Width - dx);
                    int ch = Math.Min(clampedSrc.Height, dst.Height - dy);
                    D3D11Backend.CopyPixelRows(pixels, stride, dst.CpuMirror.AsSpan(dy * dst.CpuStride + dx * 4),
                        dst.CpuStride, cw, ch, opaque);
                    var written = new HvRdpRect(dx, dy, dx + cw, dy + ch);
                    _backend.UploadCpuRectLocked(dst, written, _inFrame);
                    dst.RecordDirty(written);
                }
            }
            finally
            {
                if (snapshot is not null) ArrayPool<byte>.Shared.Return(snapshot);
            }
        }
    }
}

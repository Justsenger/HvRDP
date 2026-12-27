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
        if (!destPoints.IsEmpty)
        {
            lock (_lock)
                _frameHasNewContent = true;
        }
        _store.CacheToSurface(cacheSlot, surfaceId, destPoints);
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

            if (_backend.IsHardwareD3D11)
            {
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

            _frameHasNewContent = true;
            int sl = clampedSrc.Left;
            int st = clampedSrc.Top;
            int sr = clampedSrc.Right;
            int sb = clampedSrc.Bottom;
            int copyW = clampedSrc.Width;
            int copyH = clampedSrc.Height;

            bool anyOverlap = false;
            if (ReferenceEquals(src, dst))
            {
                for (int i = 0; i < destPoints.Length; i++)
                {
                    var (dx, dy) = destPoints[i];
                    if (dx < 0 || dy < 0 || dx >= dst.Width || dy >= dst.Height)
                        continue;
                    int cw = Math.Min(copyW, dst.Width - dx);
                    int ch = Math.Min(copyH, dst.Height - dy);
                    if (cw > 0 && ch > 0 && dx < sr && (dx + cw) > sl && dy < sb && (dy + ch) > st)
                    {
                        anyOverlap = true;
                        break;
                    }
                }
            }

            if (_backend.IsHardwareD3D11 && _backend.TryCopy(src, dst, clampedSrc, destPoints, anyOverlap))
                return;

            if (src.CpuMirror is not null && dst.CpuMirror is not null)
            {
                int scratchStride = copyW * 4;
                byte[] scratch = new byte[scratchStride * copyH];
                for (int y = 0; y < copyH; y++)
                {
                    src.CpuMirror.AsSpan((st + y) * src.CpuStride + sl * 4, scratchStride)
                        .CopyTo(scratch.AsSpan(y * scratchStride, scratchStride));
                }

                for (int i = 0; i < destPoints.Length; i++)
                {
                    var (dx, dy) = destPoints[i];
                    if (dx < 0 || dy < 0 || dx >= dst.Width || dy >= dst.Height)
                        continue;
                    int cw = Math.Min(copyW, dst.Width - dx);
                    int ch = Math.Min(copyH, dst.Height - dy);
                    if (cw <= 0 || ch <= 0)
                        continue;

                    int rowBytes = cw * 4;
                    for (int y = 0; y < ch; y++)
                    {
                        scratch.AsSpan(y * scratchStride, rowBytes)
                            .CopyTo(dst.CpuMirror.AsSpan((dy + y) * dst.CpuStride + dx * 4, rowBytes));
                    }

                    var written = new HvRdpRect(dx, dy, dx + cw, dy + ch);
                    _backend.UploadCpuRectLocked(dst, written);
                    dst.RecordDirty(written);
                }
            }
        }
    }
}

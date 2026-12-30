using HvRDP.Codecs;
using static HvRDP.Graphics.D3D11ComInterop;

namespace HvRDP.Graphics;

internal sealed unsafe partial class SurfaceStore
{
    private struct CacheSlot
    {
        public bool Occupied;
        public ulong CacheKey;
        public ushort Width;
        public ushort Height;
        public void* Texture;
        public byte[]? CpuPixels;
        public bool Opaque;

        public void Release()
        {
            SafeRelease(ref Texture);
            CpuPixels = null;
            Opaque = false;
            Occupied = false;
            CacheKey = 0;
            Width = 0;
            Height = 0;
        }
    }

    public bool SurfaceToCache(ushort surfaceId, ulong cacheKey, ushort cacheSlot, HvRdpRect srcRect)
    {
        if (cacheSlot >= HvRdpLimits.MaxBitmapCacheSlots || srcRect.IsEmpty)
            return false;

        lock (_lock)
        {
            if (_disposed)
                return false;

            GfxSurface? s = FindSurfaceLocked(surfaceId);
            if (s is null)
                return true;

            if (!CheckedRect.TryClamp(srcRect.Left, srcRect.Top, srcRect.Right, srcRect.Bottom, s.Width, s.Height, out HvRdpRect clamped) ||
                clamped.Left != srcRect.Left || clamped.Top != srcRect.Top)
            {
                return true;
            }

            int w = clamped.Width;
            int h = clamped.Height;
            EnsureCacheSlotCapacityLocked(cacheSlot);

            ref CacheSlot cs = ref _cache[cacheSlot];
            bool gpu = _backend.IsHardwareD3D11 && (s.CpuMirror is null || s.GpuAheadValid);
            bool needAlloc = cs.Width != w || cs.Height != h || (gpu ? cs.Texture == null : cs.CpuPixels is null);

            if (needAlloc)
            {
                long bytes = BgraBytes(w, h);
                long replaced = BgraBytes(cs.Width, cs.Height);
                long cacheLimit = SmallCache
                    ? 16L * 1024L * 1024L
                    : 100L * 1024L * 1024L;

                if (_cacheBytes - replaced + bytes > cacheLimit ||
                    _surfaceBytes + _cacheBytes - replaced + bytes > HvRdpLimits.MaxTotalSurfaceBytes)
                {
                    return false;
                }

                _cacheBytes -= replaced;
                cs.Release();

                if (gpu)
                {
                    if (!_backend.TryCreateCacheTexture(w, h, out cs.Texture))
                        return false;
                }
                else
                {
                    cs.CpuPixels = new byte[w * h * 4];
                }

                _cacheBytes += bytes;
                cs.Width = (ushort)w;
                cs.Height = (ushort)h;
            }

            if (gpu)
            {
                _backend.FlushUploadsLocked();
                _backend.CopyRegion(cs.Texture, 0, 0, s.TexBgra, clamped);
            }
            else
            {
                cs.Opaque = s.PixelFormat == GfxSurfacePixelFormat.Xrgb8888;
                D3D11Backend.CopyPixelRows(s.CpuMirror.AsSpan(clamped.Top * s.CpuStride + clamped.Left * 4),
                    s.CpuStride, cs.CpuPixels, w * 4, w, h, cs.Opaque);
            }
            cs.CacheKey = cacheKey;
            cs.Occupied = true;
            return true;
        }
    }

    // The caller holds the pipeline lock while sampling the frame state.
    internal void CacheToSurface(ushort cacheSlot, ushort surfaceId, ReadOnlySpan<(int X, int Y)> destPoints,
        bool deferUpload)
    {
        if (_disposed || cacheSlot >= _cache.Length || destPoints.IsEmpty) return;

        GfxSurface? dst = FindSurfaceLocked(surfaceId);
        ref CacheSlot cs = ref _cache[cacheSlot];
        if (dst is null || !cs.Occupied || (!dst.HasContent && !dst.HasCopyDestination(destPoints))) return;

        bool mirror = cs.CpuPixels is not null &&
            (!_backend.IsHardwareD3D11 || _backend.CanWriteMirrorLocked(dst));
        if (!mirror)
        {
            if (!_backend.IsHardwareD3D11) return;
            _backend.FlushUploadsLocked();
        }

        foreach (var (dx, dy) in destPoints)
        {
            if ((uint)dx >= (uint)dst.Width || (uint)dy >= (uint)dst.Height)
                continue;

            int cw = Math.Min(cs.Width, dst.Width - dx);
            int ch = Math.Min(cs.Height, dst.Height - dy);
            var drect = new HvRdpRect(dx, dy, dx + cw, dy + ch);
            if (mirror)
            {
                D3D11Backend.CopyPixelRows(cs.CpuPixels, cs.Width * 4,
                    dst.CpuMirror.AsSpan(dy * dst.CpuStride + dx * 4), dst.CpuStride, cw, ch,
                    opaque: !cs.Opaque && dst.PixelFormat == GfxSurfacePixelFormat.Xrgb8888);
                _backend.UploadCpuRectLocked(dst, drect, deferUpload);
            }
            else
            {
                _backend.TextureWriting?.Invoke(dst);
                if (cs.CpuPixels is not null)
                    _backend.UploadPixelsToTextureLocked(dst, dx, dy, cw, ch, cs.CpuPixels, cs.Width * 4, cs.Opaque);
                else
                    _backend.CopyRegion(dst.TexBgra, dx, dy, cs.Texture, new(0, 0, cw, ch));
                dst.MarkGpuAhead(drect);
            }
            dst.RecordDirty(drect);
        }
    }

    public void EvictCacheEntry(ushort cacheSlot)
    {
        lock (_lock)
        {
            if (_disposed || cacheSlot >= _cache.Length)
                return;

            ref CacheSlot cs = ref _cache[cacheSlot];
            _cacheBytes -= BgraBytes(cs.Width, cs.Height);
            cs.Release();
        }
    }
}

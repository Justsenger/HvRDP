using HvRDP.Codecs;
using static HvRDP.Graphics.D3D11ComInterop;

namespace HvRDP.Graphics;

internal sealed unsafe partial class GfxSurfacePipeline
{
    private struct CacheSlot
    {
        public bool Occupied;
        public ulong CacheKey;
        public ushort Width;
        public ushort Height;
        public void* Texture;
        public byte[]? CpuPixels;

        public void Release()
        {
            SafeRelease(ref Texture);
            CpuPixels = null;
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
            bool needAlloc = _isHardwareD3D11
                ? (cs.Texture == null || cs.Width != w || cs.Height != h)
                : (cs.CpuPixels is null || cs.Width != w || cs.Height != h);

            if (needAlloc)
            {
                long bytes = BgraBytes(w, h);
                long replaced = BgraBytes(cs.Width, cs.Height);
                long cacheLimit = (_confirmedCapsFlags & RdpgfxCapsFlags.SmallCache) != 0
                    ? 16L * 1024L * 1024L
                    : 100L * 1024L * 1024L;

                if (_cacheBytes - replaced + bytes > cacheLimit ||
                    _surfaceBytes + _cacheBytes - replaced + bytes > HvRdpLimits.MaxTotalSurfaceBytes)
                {
                    return false;
                }

                _cacheBytes -= replaced;
                cs.Release();

                if (_isHardwareD3D11)
                {
                    D3D11_TEXTURE2D_DESC td = new()
                    {
                        Width = (uint)w,
                        Height = (uint)h,
                        MipLevels = 1,
                        ArraySize = 1,
                        Format = DXGI_FORMAT_B8G8R8A8_UNORM,
                        SampleDesc = new DXGI_SAMPLE_DESC { Count = 1, Quality = 0 },
                        Usage = D3D11_USAGE_DEFAULT,
                        BindFlags = D3D11_BIND_SHADER_RESOURCE,
                        CPUAccessFlags = 0,
                        MiscFlags = 0,
                    };

                    if (Failed(Device_CreateTexture2D(_dev, in td, out cs.Texture)) || cs.Texture == null)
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

            if (_isHardwareD3D11 && cs.Texture != null)
            {
                D3D11_BOX sbox = new()
                {
                    Left = (uint)clamped.Left,
                    Top = (uint)clamped.Top,
                    Front = 0,
                    Right = (uint)(clamped.Left + w),
                    Bottom = (uint)(clamped.Top + h),
                    Back = 1,
                };
                Context_CopySubresourceRegion(_ctx, cs.Texture, 0, 0, 0, 0, s.TexBgra, 0, &sbox);
                cs.CacheKey = cacheKey;
                cs.Occupied = true;
            }
            else if (!_isHardwareD3D11 && cs.CpuPixels is not null && s.CpuMirror is not null)
            {
                int rowBytes = w * 4;
                for (int y = 0; y < h; y++)
                {
                    s.CpuMirror.AsSpan((clamped.Top + y) * s.CpuStride + clamped.Left * 4, rowBytes)
                        .CopyTo(cs.CpuPixels.AsSpan(y * rowBytes, rowBytes));
                }
                cs.CacheKey = cacheKey;
                cs.Occupied = true;
            }

            return true;
        }
    }

    public void CacheToSurface(ushort cacheSlot, ushort surfaceId, ReadOnlySpan<(int X, int Y)> destPoints)
    {
        if (destPoints.IsEmpty)
            return;

        lock (_lock)
        {
            if (_disposed || cacheSlot >= _cache.Length)
                return;

            GfxSurface? dst = FindSurfaceLocked(surfaceId);
            ref CacheSlot cs = ref _cache[cacheSlot];
            if (dst is null || !cs.Occupied)
                return;

            for (int i = 0; i < destPoints.Length; i++)
            {
                var (dx, dy) = destPoints[i];
                if (dx < 0 || dy < 0 || dx >= dst.Width || dy >= dst.Height)
                    continue;

                int cw = Math.Min(cs.Width, dst.Width - dx);
                int ch = Math.Min(cs.Height, dst.Height - dy);
                if (cw <= 0 || ch <= 0)
                    continue;

                if (_isHardwareD3D11 && cs.Texture != null)
                {
                    D3D11_BOX sbox = new() { Left = 0, Top = 0, Front = 0, Right = (uint)cw, Bottom = (uint)ch, Back = 1 };
                    Context_CopySubresourceRegion(_ctx, dst.TexBgra, 0, (uint)dx, (uint)dy, 0, cs.Texture, 0, &sbox);
                    var drect = new HvRdpRect(dx, dy, dx + cw, dy + ch);
                    dst.MarkGpuAhead(drect);
                    dst.RecordDirty(drect);
                }
                else if (!_isHardwareD3D11 && cs.CpuPixels is not null && dst.CpuMirror is not null)
                {
                    int srcStride = cs.Width * 4;
                    int rowBytes = cw * 4;
                    for (int y = 0; y < ch; y++)
                    {
                        cs.CpuPixels.AsSpan(y * srcStride, rowBytes)
                            .CopyTo(dst.CpuMirror.AsSpan((dy + y) * dst.CpuStride + dx * 4, rowBytes));
                    }
                    dst.RecordDirty(new HvRdpRect(dx, dy, dx + cw, dy + ch));
                }
            }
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

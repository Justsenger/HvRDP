using HvRDP.Codecs;

namespace HvRDP.Graphics;

internal sealed unsafe partial class SurfaceStore(object _lock, D3D11Backend _backend,
    IGfxSoftwareCodecProvider? _softwareCodecs)
{
    private readonly List<GfxSurface> _surfaces = new(8);
    private CacheSlot[] _cache = [];
    private long _surfaceBytes;
    private long _cacheBytes;
    private int _outputWidth;
    private int _outputHeight;
    private readonly List<GfxSurface> _mappings = [];
    internal bool HasMappedSurface => _mappings.Count != 0;
    private GfxSurface? _mappedCanvas;

    private bool _disposed;
    internal bool SmallCache { get; set; }
    internal IReadOnlyList<GfxSurface> Mappings => _mappings;

    internal void SetOutput(int width, int height)
    {
        _outputWidth = width;
        _outputHeight = height;
    }

    internal void Dispose()
    {
        _disposed = true;
        FreeAllSurfacesLocked();
        EvictAllCacheLocked();
    }

    internal GfxSurface? FindSurfaceLocked(ushort surfaceId)
    {
        for (int i = 0; i < _surfaces.Count; i++)
        {
            if (_surfaces[i].SurfaceId == surfaceId)
                return _surfaces[i];
        }
        return null;
    }

    private void EnsureCacheSlotCapacityLocked(ushort slot)
    {
        if (slot < _cache.Length)
            return;
        int nextCap = Math.Max(64, _cache.Length);
        while (nextCap <= slot)
            nextCap *= 2;
        if (nextCap > HvRdpLimits.MaxBitmapCacheSlots)
            nextCap = HvRdpLimits.MaxBitmapCacheSlots;
        Array.Resize(ref _cache, nextCap);
    }

    internal void FreeAllSurfacesLocked()
    {
        _backend.DiscardUploadsLocked();
        for (int i = 0; i < _surfaces.Count; i++)
        {
            _softwareCodecs?.DeleteSurfaceContext(_surfaces[i].SurfaceId);
            _surfaces[i].Dispose();
        }
        _mappings.Clear();
        _mappedCanvas?.Dispose();
        _mappedCanvas = null;
        _surfaces.Clear();
        _surfaceBytes = 0;
    }

    internal void EvictAllCacheLocked()
    {
        for (int i = 0; i < _cache.Length; i++)
            _cache[i].Release();
        _cacheBytes = 0;
    }

    internal static bool IsValidSurfaceSize(int width, int height) =>
        width > 0 && height > 0 &&
        width <= HvRdpLimits.MaxSurfaceDimension &&
        height <= HvRdpLimits.MaxSurfaceDimension &&
        BgraBytes(width, height) <= HvRdpLimits.MaxFrameBufferBytes;

    private static long BgraBytes(int width, int height) => (long)width * height * 4L;

    public bool CreateSurface(ushort surfaceId, int width, int height, GfxSurfacePixelFormat pixelFormat)
    {
        if (!IsValidSurfaceSize(width, height))
            return false;

        long bytes = BgraBytes(width, height);
        lock (_lock)
        {
            if (_disposed)
                return false;

            GfxSurface? existing = FindSurfaceLocked(surfaceId);
            long replaced = existing is not null ? BgraBytes(existing.Width, existing.Height) : 0;
            if ((existing is null && _surfaces.Count >= HvRdpLimits.MaxGfxSurfaces) ||
                _surfaceBytes - replaced + _cacheBytes + bytes > HvRdpLimits.MaxTotalSurfaceBytes)
            {
                return false;
            }

            if (existing is not null)
            {
                _surfaceBytes -= replaced;
                _softwareCodecs?.DeleteSurfaceContext(existing.SurfaceId);
                _ = _surfaces.Remove(existing);
                UnmapLocked(existing);
                _backend.DiscardUploadLocked(existing);
                existing.Dispose();
            }

            var s = new GfxSurface
            {
                SurfaceId = surfaceId,
                Width = width,
                Height = height,
                PixelFormat = pixelFormat,
            };

            if (_backend.IsHardwareD3D11)
            {
                if (!_backend.CreateTexture(s)) return false;
            }
            else
            {
                s.CpuStride = width * 4;
                s.CpuMirror = new byte[s.CpuStride * height];
                D3D11Backend.ForceOpaqueAlpha(s.CpuMirror, s.CpuStride, new HvRdpRect(0, 0, width, height));
            }

            _softwareCodecs?.CreateSurfaceContext(surfaceId, width, height);
            _surfaceBytes += bytes;
            _surfaces.Add(s);
            return true;
        }
    }

    internal void DeleteEncodingContext(ushort surfaceId, uint contextId)
    {
        lock (_lock) _softwareCodecs?.DeleteEncodingContext(surfaceId, contextId);
    }

    public void DeleteSurface(ushort surfaceId)
    {
        lock (_lock)
        {
            if (_disposed)
                return;

            _softwareCodecs?.DeleteSurfaceContext(surfaceId);

            for (int i = 0; i < _surfaces.Count; i++)
            {
                if (_surfaces[i].SurfaceId == surfaceId)
                {
                    GfxSurface victim = _surfaces[i];
                    _surfaceBytes -= BgraBytes(victim.Width, victim.Height);
                    _surfaces.RemoveAt(i);
                    UnmapLocked(victim);
                    _backend.DiscardUploadLocked(victim);
                    victim.Dispose();
                    break;
                }
            }
        }
    }

    internal void MapLocked(GfxSurface s, ulong? window, int x, int y, int sourceW, int sourceH, int targetW, int targetH)
    {
        if (window is null)
            (sourceW, sourceH) = (s.Width, s.Height);
        if (targetW == 0 && targetH == 0)
            (targetW, targetH) = (sourceW, sourceH);

        if (sourceW > s.Width || sourceH > s.Height || !IsValidSurfaceSize(sourceW, sourceH) ||
            !IsValidSurfaceSize(targetW, targetH) || x < 0 || y < 0)
            throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Invalid graphics surface mapping.");

        // Each window has one binding. Desktop surfaces may occupy adjacent rectangles.
        for (int i = _mappings.Count - 1; i >= 0; i--)
        {
            var old = _mappings[i];
            if (old == s || (old.WindowId == window &&
                (window.HasValue || (old.OriginX == x && old.OriginY == y))))
                UnmapLocked(old);
        }

        s.OriginX = x;
        s.OriginY = y;
        s.WindowId = window;
        s.SourceWidth = sourceW;
        s.SourceHeight = sourceH;
        s.TargetWidth = targetW;
        s.TargetHeight = targetH;
        s.FrameDirtyFull = true;
        _mappings.Add(s);
    }

    private void UnmapLocked(GfxSurface s)
    {
        if (!_mappings.Remove(s))
            return;
        foreach (var other in _mappings)
            other.FrameDirtyFull = true;
    }

    internal GfxSurface? GetActiveMappingLocked()
    {
        // Console consumers own a single output. Keep independent RemoteApp bindings
        // and select the last updated window only when there is no desktop output.
        GfxSurface? window = null;
        for (int i = _mappings.Count - 1; i >= 0; i--)
        {
            var s = _mappings[i];
            if (!s.HasContent)
                continue;
            if (!s.WindowId.HasValue)
                return s;
            if (window is null || (s.FrameDirtyFull || s.FrameDirtyCount != 0) &&
                !window.FrameDirtyFull && window.FrameDirtyCount == 0)
                window = s;
        }
        return window;
    }

    internal (int Width, int Height) GetMappingSizeLocked(GfxSurface s) =>
        s.WindowId.HasValue || _outputWidth == 0 ? (s.TargetWidth, s.TargetHeight) : (_outputWidth, _outputHeight);

    internal bool IsDirectMappingLocked(GfxSurface s, int w, int h) =>
        (_mappings.Count == 1 || s.WindowId.HasValue) && s.OriginX == 0 && s.OriginY == 0 &&
        s.Width == w && s.Height == h && s.SourceWidth == w && s.SourceHeight == h &&
        s.TargetWidth == w && s.TargetHeight == h;

    internal bool HasMappedChangesLocked(GfxSurface active)
    {
        foreach (var s in _mappings)
            if (s.WindowId == active.WindowId && s.HasContent && (s.FrameDirtyFull || s.FrameDirtyCount != 0))
                return true;
        return false;
    }

    internal void ClearMappedDirtyLocked(GfxSurface active)
    {
        foreach (var s in _mappings)
        {
            if (s.WindowId != active.WindowId)
                continue;
            s.FrameDirtyCount = 0;
            s.FrameDirtyFull = false;
        }
    }

    internal GfxSurface GetCanvasLocked(int w, int h)
    {
        if (_mappedCanvas is null || _mappedCanvas.Width != w || _mappedCanvas.Height != h)
        {
            _mappedCanvas?.Dispose();
            _mappedCanvas = new GfxSurface { Width = w, Height = h };
        }
        return _mappedCanvas;
    }

    internal void* GetMappedTextureLocked(GfxSurface active, int w, int h)
    {
        if (IsDirectMappingLocked(active, w, h))
            return active.TexBgra;
        var texture = _backend.RenderCanvas(GetCanvasLocked(w, h), active, _mappings, w, h);
        if (texture == null && _mappedCanvas is { } canvas && canvas.TexBgra == null)
            _mappedCanvas = null;
        return texture;
    }
}

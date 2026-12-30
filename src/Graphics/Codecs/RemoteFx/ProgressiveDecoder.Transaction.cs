using System.Runtime.InteropServices;

namespace HvRDP.Codecs;

internal sealed partial class ProgressiveDecoder
{
    // SurfaceReplay binds the sole public instance method to an eleven-parameter delegate.
    public bool TryDecompress(ushort surfaceId, uint frameId, ReadOnlySpan<byte> src, Span<byte> dst,
        int dstStride, bool dstHasAlpha, int surfaceWidth, int surfaceHeight, int destX, int destY, Region16 invalidRegion)
        => TryDecompress(surfaceId, frameId, src, dst, dstStride, dstHasAlpha,
            surfaceWidth, surfaceHeight, destX, destY, invalidRegion, 0);

    internal bool TryDecompress(
        ushort surfaceId,
        uint frameId,
        ReadOnlySpan<byte> src,
        Span<byte> dst,
        int dstStride,
        bool dstHasAlpha,
        int surfaceWidth,
        int surfaceHeight,
        int destX,
        int destY,
        Region16 invalidRegion, uint contextId)
    {
        invalidRegion.Clear();
        lock (_gate)
        {
            return Prepare(surfaceId, frameId, src, dst.Length, dstStride, surfaceWidth, surfaceHeight, destX, destY, contextId)
                && Commit(dst, dstHasAlpha, invalidRegion);
        }
    }

    // Lifecycle operations may run under the pipeline lock. Never hold _gate
    // while acquiring that lock. Only the receive thread prepares a transaction.
    private readonly object _gate = new();
    private bool _disposed;
    private ProgressiveSurfaceContext? _prepared;
    private int _stride, _length;
    private uint _frameId, _contextId;

    internal bool Prepare(ushort surfaceId, uint frameId, ReadOnlySpan<byte> src,
        int length, int stride, int width, int height, int x, int y, uint contextId)
    {
        lock (_gate)
        {
            if (_disposed || _prepared != null) return false;
            return PrepareCore(surfaceId, frameId, src, length, stride, width, height, x, y, contextId);
        }
    }

    private bool PrepareCore(ushort surfaceId, uint frameId, ReadOnlySpan<byte> src,
        int dstLength, int dstStride, int surfaceWidth, int surfaceHeight, int destX, int destY, uint contextId)
    {
        _hadNonUpgradeTile = false;
        _hadUpgradeTile = false;
        LastFrameWasUpgradeOnly = false;
        if (src.IsEmpty || dstLength <= 0)
            return false;
        if (destX < 0 || destY < 0 || destX > ushort.MaxValue || destY > ushort.MaxValue)
            return false;

        var key = (surfaceId, contextId);
        if (!_surfaces.TryGetValue(key, out ProgressiveSurfaceContext? surface) ||
            surface.Width != surfaceWidth || surface.Height != surfaceHeight)
        {
            if (surfaceWidth <= 0 || surfaceHeight <= 0 || surfaceWidth > HvRdpLimits.MaxSurfaceDimension ||
                surfaceHeight > HvRdpLimits.MaxSurfaceDimension ||
                (surface is null && _surfaces.Count >= HvRdpLimits.MaxGfxSurfaces * 4)) return false;
            bool known = _history.TryGetValue(surfaceId, out var history);
            if (!known && _history.Count >= HvRdpLimits.MaxGfxSurfaces) return false;
            var latest = known && history.Width == surfaceWidth && history.Height == surfaceHeight
                ? history.Tiles : null;
            surface = new ProgressiveSurfaceContext(surfaceId, surfaceWidth, surfaceHeight, latest,
                latest is null ? null : history.Frame);
        }

        // Keep pre-update coefficients immutable. Each region references its own tile version.
        if (surface.Frame.Id != frameId) surface.Frame.Tiles.Clear();
        surface.Frame.Id = null;
        _contextFlags = surface.ContextFlags;
        _prepared = surface;
        _length = dstLength;
        _stride = dstStride;
        _frameId = frameId;
        _contextId = contextId;
        bool ready = false;
        try
        {
            if (!ParseFrame(src, surface, dstLength, dstStride, destX, destY, _draws)) return false;
            _unions.Clear();
            foreach (var draw in _draws) _unions.Add(draw.Rect);
            return ready = true;
        }
        finally
        {
            if (!ready) Finish();
        }
    }

    internal bool Commit(Span<byte> dst, bool dstHasAlpha, Region16 invalidRegion)
    {
        lock (_gate)
        {
            if (_prepared is not { } surface) return false;
            try
            {
                if (dst.Length < _length) return false;
                invalidRegion.SetUnion(CollectionsMarshal.AsSpan(_unions));
                BlitTiles(dst, dstHasAlpha);
                CommitHistory(surface);
                return true;
            }
            finally { Finish(); }
        }
    }

    private unsafe void BlitTiles(Span<byte> dst, bool dstHasAlpha)
    {
        // UpdateTiles checked every source and destination window before any write.
        fixed (byte* target = dst)
        {
            foreach (var draw in _draws)
            {
                var r = draw.Rect;
                int bytes = r.Width * 4;
                fixed (byte* pixels = draw.Tile.Bgra)
                {
                    byte* src = pixels + draw.SourceY * 256 + draw.SourceX * 4;
                    byte* output = target + r.Top * _stride + r.Left * 4;
                    for (int y = 0; y < r.Height; y++, src += 256, output += _stride)
                    {
                        if (!dstHasAlpha) Buffer.MemoryCopy(src, output, bytes, bytes);
                        else BgraRows.Copy(new(src, bytes), new(output, bytes), keepAlpha: true);
                    }
                }
            }
        }
    }

    private void CommitHistory(ProgressiveSurfaceContext surface)
    {
        ushort surfaceId = surface.SurfaceId;
        foreach (var (index, tile) in surface.Pending)
        {
            Release(surface.Latest[index]);
            Release(surface.Tiles[index]);
            tile.Owners += 2;
            surface.Latest[index] = surface.Tiles[index] = tile;
        }
        surface.ContextFlags = _contextFlags;
        surface.Frame.Id = _frameId;
        if (_history.TryGetValue(surfaceId, out var prior) && prior.Tiles != surface.Latest)
            RemoveSurface(surfaceId);
        _history[surfaceId] = (surface.Width, surface.Height, surface.Latest, surface.Frame);
        _surfaces[(surfaceId, _contextId)] = surface;
        LastFrameWasUpgradeOnly = _hadUpgradeTile && !_hadNonUpgradeTile;
    }

    internal void Cancel()
    {
        lock (_gate) Finish();
    }

    private void Finish()
    {
        if (_prepared is not { } surface) return;
        _prepared = null;
        if (surface.Frame.Id is null) surface.Frame.Tiles.Clear();
        surface.Pending.Clear();
        _draws.Clear();
        _regionTiles.Clear();
        foreach (var tile in _rented)
        {
            tile.Base = null;
            Release(tile);
        }
        _rented.Clear();
    }
}

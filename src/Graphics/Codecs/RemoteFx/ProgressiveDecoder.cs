using System.Buffers;
using System.Buffers.Binary;

namespace HvRDP.Codecs;

/// <summary>
/// RemoteFX Progressive (<c>CAPROGRESSIVE</c> / <c>CAPROGRESSIVE_V2</c>)
/// stateful decoder supporting per-surface <c>64x64</c> tile grids, <c>TILE_SIMPLE</c>, <c>TILE_FIRST</c>,
/// <c>TILE_UPGRADE</c> (<c>SRL</c> + <c>RAW</c> bitplane refinement), standard &amp; reduce-extrapolate DWT,
/// and exact <see cref="Region16"/> non-rectangular tile clipping preserving destination alpha.
/// </summary>
internal sealed partial class ProgressiveDecoder
{
    private const ushort WbtSync = 0xCCC0;
    private const ushort WbtFrameBegin = 0xCCC1;
    private const ushort WbtFrameEnd = 0xCCC2;
    private const ushort WbtContext = 0xCCC3;
    private const ushort WbtRegion = 0xCCC4;
    private const ushort WbtTileSimple = 0xCCC5;
    private const ushort WbtTileFirst = 0xCCC6;
    private const ushort WbtTileUpgrade = 0xCCC7;

    private const byte FlagWbtSync = 0x01;
    private const byte FlagWbtFrameBegin = 0x02;
    private const byte FlagWbtFrameEnd = 0x04;
    private const byte FlagWbtContext = 0x08;
    private const byte FlagWbtRegion = 0x10;

    private const byte RfxSubbandDiffing = 0x01;
    private const byte RfxTileDifference = 0x01;
    private const byte RfxDwtReduceExtrapolate = 0x01;

    private readonly Dictionary<(ushort Surface, uint Context), ProgressiveSurfaceContext> _surfaces = [];
    // A surface can remain visible with no live encoding contexts between frames.
    private readonly Dictionary<ushort, (int Width, int Height, ProgressiveTile?[] Tiles, SurfaceFrame Frame)> _history = [];
    internal int ContextCount => _surfaces.Count;

    private readonly short[] _bufY = new short[4096];
    private readonly short[] _bufCb = new short[4096];
    private readonly short[] _bufCr = new short[4096];
    private readonly short[] _dwtTemp = new short[4096];

    private readonly List<(ushort X, ushort Y, ushort W, ushort H)> _regionRects = [];
    private readonly ComponentQuant[] _regionQuants = new ComponentQuant[8];
    private readonly ProgressiveCodecQuant[] _regionProgQuants = new ProgressiveCodecQuant[256];
    private readonly List<ProgressiveTile> _regionTiles = [];
    private readonly List<Blit> _draws = [];
    private readonly Region16 _clip = new();
    private readonly Region16 _update = new();

    private ProgressiveCodecQuant _quantProgValFull = new() { Quality = 100 };
    private byte _contextFlags;
    private byte _state;
    private byte _numQuant;
    private byte _numProgQuant;
    private byte _regionFlags;
    private bool _hadNonUpgradeTile;
    private bool _hadUpgradeTile;
    internal bool LastFrameWasUpgradeOnly { get; private set; }

    public void Reset()
    {
        _surfaces.Clear();
        _history.Clear();
        _regionTiles.Clear();
        _regionRects.Clear();
        _contextFlags = 0;
        _state = 0;
        _hadNonUpgradeTile = false;
        _hadUpgradeTile = false;
        LastFrameWasUpgradeOnly = false;
    }

    public void CreateSurfaceContext(ushort surfaceId, int width, int height)
    {
        if (width <= 0 || height <= 0 || width > HvRdpLimits.MaxSurfaceDimension || height > HvRdpLimits.MaxSurfaceDimension)
            return;
        DeleteSurfaceContext(surfaceId);
    }

    public void DeleteSurfaceContext(ushort surfaceId)
    {
        _history.Remove(surfaceId);
        foreach (var key in _surfaces.Keys.Where(k => k.Surface == surfaceId).ToArray())
            _surfaces.Remove(key);
    }

    public void DeleteEncodingContext(ushort surfaceId, uint contextId)
    {
        _surfaces.Remove((surfaceId, contextId));
    }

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
        _hadNonUpgradeTile = false;
        _hadUpgradeTile = false;
        LastFrameWasUpgradeOnly = false;
        if (src.IsEmpty || dst.IsEmpty)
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
        var draws = _draws;
        try
        {
            if (!ParseFrame(src, surface, dst.Length, dstStride, destX, destY, draws)) return false;
            foreach (var draw in draws)
            {
                var r = draw.Rect;
                for (int y = 0; y < r.Height; y++)
                {
                    var input = draw.Tile.Bgra.AsSpan((draw.SourceY + y) * 256 + draw.SourceX * 4, r.Width * 4);
                    var output = dst.Slice((r.Top + y) * dstStride + r.Left * 4, r.Width * 4);
                    if (!dstHasAlpha) input.CopyTo(output);
                    else BgraRows.Copy(input, output, keepAlpha: true);
                }
                invalidRegion.UnionRect(r);
            }
            foreach (var (index, tile) in surface.Pending)
                surface.Latest[index] = surface.Tiles[index] = tile;
            surface.ContextFlags = _contextFlags;
            surface.Frame.Id = frameId;
            if (_history.TryGetValue(surfaceId, out var prior) && prior.Tiles != surface.Latest)
                DeleteSurfaceContext(surfaceId);
            _history[surfaceId] = (surfaceWidth, surfaceHeight, surface.Latest, surface.Frame);
            _surfaces[key] = surface;
            LastFrameWasUpgradeOnly = _hadUpgradeTile && !_hadNonUpgradeTile;
            return true;
        }
        finally
        {
            if (surface.Frame.Id is null) surface.Frame.Tiles.Clear();
            surface.Pending.Clear();
            draws.Clear();
            _regionTiles.Clear();
        }
    }

    private bool ParseFrame(ReadOnlySpan<byte> src, ProgressiveSurfaceContext surface, int dstLength,
        int dstStride, int destX, int destY, List<Blit> draws)
    {
        _state = 0;
        _regionRects.Clear();
        int pos = 0;

        while (pos < src.Length)
        {
            if (src.Length - pos < 6)
                return false;

            ushort blockType = BinaryPrimitives.ReadUInt16LittleEndian(src.Slice(pos, 2));
            uint blockLen = BinaryPrimitives.ReadUInt32LittleEndian(src.Slice(pos + 2, 4));
            if (blockLen < 6 || blockLen > (uint)(src.Length - pos))
                return false;

            int subStart = pos + 6;
            int subLen = (int)blockLen - 6;
            ReadOnlySpan<byte> sub = src.Slice(subStart, subLen);
            pos += (int)blockLen;

            switch (blockType)
            {
                case WbtSync:
                {
                    if (blockLen != 12 || sub.Length != 6)
                        return false;
                    uint magic = BinaryPrimitives.ReadUInt32LittleEndian(sub[0..4]);
                    ushort ver = BinaryPrimitives.ReadUInt16LittleEndian(sub[4..6]);
                    if (magic != 0xCACCACCAu || ver != 0x0100)
                        return false;
                    _state |= FlagWbtSync;
                    break;
                }

                case WbtFrameBegin:
                {
                    if (blockLen != 12 || sub.Length != 6)
                        return false;
                    if ((_state & (FlagWbtFrameBegin | FlagWbtFrameEnd)) != 0)
                        return false;
                    _state |= FlagWbtFrameBegin;
                    break;
                }

                case WbtFrameEnd:
                {
                    if (blockLen != 6 || sub.Length != 0)
                        return false;
                    _state |= FlagWbtFrameEnd;
                    break;
                }

                case WbtContext:
                {
                    if (blockLen != 10 || sub.Length != 4)
                        return false;
                    ushort tileSize = BinaryPrimitives.ReadUInt16LittleEndian(sub[1..3]);
                    if (tileSize != 64)
                        return false;
                    _contextFlags = sub[3];
                    _state |= FlagWbtContext;
                    break;
                }

                case WbtRegion:
                {
                    _regionTiles.Clear();
                    _regionRects.Clear();
                    if (!ParseAndProcessRegion(src, subStart, subLen, surface))
                        return false;
                    if (_regionRects.Count == 0)
                        break;
                    foreach (var tile in _regionTiles)
                        surface.Frame.Tiles[(tile.XIdx, tile.YIdx)] = tile;
                    if (!UpdateTiles(surface, dstLength, dstStride, destX, destY, draws))
                        return false;
                    break;
                }

                default:
                    return false;
            }
        }

        if (pos != src.Length)
            return false;

        return true;
    }

    private bool ParseAndProcessRegion(
        ReadOnlySpan<byte> fullStream,
        int subStart,
        int subLen,
        ProgressiveSurfaceContext surface)
    {
        ReadOnlySpan<byte> sub = fullStream.Slice(subStart, subLen);
        if (sub.Length < 12)
            return false;

        byte tileSize = sub[0];
        ushort numRects = BinaryPrimitives.ReadUInt16LittleEndian(sub[1..3]);
        byte numQuant = sub[3];
        byte numProgQuant = sub[4];
        byte regionFlags = sub[5];
        ushort numTiles = BinaryPrimitives.ReadUInt16LittleEndian(sub[6..8]);
        uint tileDataSize = BinaryPrimitives.ReadUInt32LittleEndian(sub[8..12]);

        if (tileSize != 64 || numRects < 1 || numQuant > _regionQuants.Length)
            return false;

        long rem = sub.Length - 12;
        long neededMeta = (long)numRects * 8L + (long)numQuant * 5L + (long)numProgQuant * 16L;
        if (rem < neededMeta + tileDataSize)
            return false;

        if ((_state & FlagWbtFrameBegin) == 0 || (_state & FlagWbtFrameEnd) != 0)
        {
            // Per progressive.c:2192-2201, skip regions outside FRAME_BEGIN..FRAME_END if header valid.
            return true;
        }

        _state |= FlagWbtRegion;
        _numQuant = numQuant;
        _numProgQuant = numProgQuant;
        _regionFlags = regionFlags;

        int off = 12;
        for (int i = 0; i < numRects; i++)
        {
            ushort rx = BinaryPrimitives.ReadUInt16LittleEndian(sub.Slice(off, 2));
            ushort ry = BinaryPrimitives.ReadUInt16LittleEndian(sub.Slice(off + 2, 2));
            ushort rw = BinaryPrimitives.ReadUInt16LittleEndian(sub.Slice(off + 4, 2));
            ushort rh = BinaryPrimitives.ReadUInt16LittleEndian(sub.Slice(off + 6, 2));
            _regionRects.Add((rx, ry, rw, rh));
            off += 8;
        }

        for (int i = 0; i < numQuant; i++)
        {
            var q = ComponentQuant.Read(sub.Slice(off, 5));
            if (!q.AllInRange(6, 15))
                return false;
            _regionQuants[i] = q;
            off += 5;
        }

        for (int i = 0; i < numProgQuant; i++)
        {
            _regionProgQuants[i] = new ProgressiveCodecQuant
            {
                Quality = sub[off],
                Y = ComponentQuant.Read(sub.Slice(off + 1, 5)),
                Cb = ComponentQuant.Read(sub.Slice(off + 6, 5)),
                Cr = ComponentQuant.Read(sub.Slice(off + 11, 5)),
            };
            var prog = _regionProgQuants[i];
            if (!prog.Y.AllInRange(0, 10) || !prog.Cb.AllInRange(0, 10) || !prog.Cr.AllInRange(0, 10))
                return false;
            off += 16;
        }

        int tilesStart = subStart + off;
        int tilesEnd = tilesStart + (int)tileDataSize;
        int tPos = tilesStart;
        int count = 0;

        while (tPos + 6 <= tilesEnd)
        {
            ushort tBlockType = BinaryPrimitives.ReadUInt16LittleEndian(fullStream.Slice(tPos, 2));
            uint tBlockLen = BinaryPrimitives.ReadUInt32LittleEndian(fullStream.Slice(tPos + 2, 4));
            if (tBlockLen < 6 || tBlockLen > (uint)(tilesEnd - tPos))
                return false;

            int bodyStart = tPos + 6;
            int bodyLen = (int)tBlockLen - 6;
            ReadOnlySpan<byte> ts = fullStream.Slice(bodyStart, bodyLen);

            switch (tBlockType)
            {
                case WbtTileSimple:
                case WbtTileFirst:
                {
                    _hadNonUpgradeTile = true;
                    bool simple = tBlockType == WbtTileSimple;
                    int hdrLen = simple ? 16 : 17;
                    if (bodyLen < hdrLen)
                        return false;

                    byte qY = ts[0];
                    byte qCb = ts[1];
                    byte qCr = ts[2];
                    ushort xIdx = BinaryPrimitives.ReadUInt16LittleEndian(ts[3..5]);
                    ushort yIdx = BinaryPrimitives.ReadUInt16LittleEndian(ts[5..7]);
                    byte flags = ts[7];
                    byte quality = simple ? (byte)0xFF : ts[8];
                    int lenPos = simple ? 8 : 9;

                    ushort yLen = BinaryPrimitives.ReadUInt16LittleEndian(ts.Slice(lenPos, 2));
                    ushort cbLen = BinaryPrimitives.ReadUInt16LittleEndian(ts.Slice(lenPos + 2, 2));
                    ushort crLen = BinaryPrimitives.ReadUInt16LittleEndian(ts.Slice(lenPos + 4, 2));
                    ushort tailLen = BinaryPrimitives.ReadUInt16LittleEndian(ts.Slice(lenPos + 6, 2));

                    if (hdrLen + yLen + cbLen + crLen + tailLen != bodyLen)
                        return false;
                    if (xIdx >= surface.GridWidth || yIdx >= surface.GridHeight)
                        return false;

                    ProgressiveTile tile = new();
                    tile.BlockType = tBlockType;
                    tile.QuantIdxY = qY;
                    tile.QuantIdxCb = qCb;
                    tile.QuantIdxCr = qCr;
                    tile.XIdx = xIdx;
                    tile.YIdx = yIdx;
                    tile.Flags = flags;
                    tile.Quality = quality;
                    tile.X = xIdx * 64;
                    tile.Y = yIdx * 64;

                    int dOff = bodyStart + hdrLen;
                    tile.YOff = dOff;
                    tile.YLen = yLen;
                    dOff += yLen;
                    tile.CbOff = dOff;
                    tile.CbLen = cbLen;
                    dOff += cbLen;
                    tile.CrOff = dOff;
                    tile.CrLen = crLen;

                    if (count >= numTiles)
                        return false;

                    _regionTiles.Add(tile);
                    break;
                }

                case WbtTileUpgrade:
                {
                    _hadUpgradeTile = true;
                    if (bodyLen < 20)
                        return false;

                    byte qY = ts[0];
                    byte qCb = ts[1];
                    byte qCr = ts[2];
                    ushort xIdx = BinaryPrimitives.ReadUInt16LittleEndian(ts[3..5]);
                    ushort yIdx = BinaryPrimitives.ReadUInt16LittleEndian(ts[5..7]);
                    byte quality = ts[7];
                    ushort ySrlLen = BinaryPrimitives.ReadUInt16LittleEndian(ts[8..10]);
                    ushort yRawLen = BinaryPrimitives.ReadUInt16LittleEndian(ts[10..12]);
                    ushort cbSrlLen = BinaryPrimitives.ReadUInt16LittleEndian(ts[12..14]);
                    ushort cbRawLen = BinaryPrimitives.ReadUInt16LittleEndian(ts[14..16]);
                    ushort crSrlLen = BinaryPrimitives.ReadUInt16LittleEndian(ts[16..18]);
                    ushort crRawLen = BinaryPrimitives.ReadUInt16LittleEndian(ts[18..20]);

                    if (20 + ySrlLen + yRawLen + cbSrlLen + cbRawLen + crSrlLen + crRawLen != bodyLen)
                        return false;
                    if (xIdx >= surface.GridWidth || yIdx >= surface.GridHeight)
                        return false;

                    ProgressiveTile tile = new();
                    tile.BlockType = tBlockType;
                    tile.QuantIdxY = qY;
                    tile.QuantIdxCb = qCb;
                    tile.QuantIdxCr = qCr;
                    tile.XIdx = xIdx;
                    tile.YIdx = yIdx;
                    tile.Flags = 0;
                    tile.Quality = quality;
                    tile.X = xIdx * 64;
                    tile.Y = yIdx * 64;

                    int dOff = bodyStart + 20;
                    tile.YSrlOff = dOff; tile.YSrlLen = ySrlLen; dOff += ySrlLen;
                    tile.YRawOff = dOff; tile.YRawLen = yRawLen; dOff += yRawLen;
                    tile.CbSrlOff = dOff; tile.CbSrlLen = cbSrlLen; dOff += cbSrlLen;
                    tile.CbRawOff = dOff; tile.CbRawLen = cbRawLen; dOff += cbRawLen;
                    tile.CrSrlOff = dOff; tile.CrSrlLen = crSrlLen; dOff += crSrlLen;
                    tile.CrRawOff = dOff; tile.CrRawLen = crRawLen;

                    if (count >= numTiles)
                        return false;

                    _regionTiles.Add(tile);
                    break;
                }

                default:
                    return false;
            }

            tPos += (int)tBlockLen;
            count++;
        }

        if (tPos != tilesEnd || count != numTiles)
            return false;

        // Ensure trailing unused bytes in region (if any) are accounted for in subLen
        for (int i = 0; i < _regionTiles.Count; i++)
        {
            ProgressiveTile tile = _regionTiles[i];
            int zIdx = tile.YIdx * surface.GridWidth + tile.XIdx;
            surface.AttachTile(zIdx, tile, tile.BlockType != WbtTileUpgrade && (tile.Flags & RfxTileDifference) != 0);
            bool ok = tile.BlockType == WbtTileUpgrade
                ? DecompressTileUpgrade(fullStream, tile)
                : DecompressTileFirst(fullStream, tile);
            if (!ok)
                return false;
        }

        return true;
    }
}

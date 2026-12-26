using System.Buffers;
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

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

    internal struct ComponentQuant
    {
        public byte LL3, HL3, LH3, HH3, HL2, LH2, HH2, HL1, LH1, HH1;

        public static ComponentQuant Read(ReadOnlySpan<byte> s)
        {
            return new ComponentQuant
            {
                LL3 = (byte)(s[0] & 0x0F),
                HL3 = (byte)(s[0] >> 4),
                LH3 = (byte)(s[1] & 0x0F),
                HH3 = (byte)(s[1] >> 4),
                HL2 = (byte)(s[2] & 0x0F),
                LH2 = (byte)(s[2] >> 4),
                HH2 = (byte)(s[3] & 0x0F),
                HL1 = (byte)(s[3] >> 4),
                LH1 = (byte)(s[4] & 0x0F),
                HH1 = (byte)(s[4] >> 4),
            };
        }

        public readonly bool AllInRange(byte min, byte max) =>
            LL3 >= min && LL3 <= max &&
            HL3 >= min && HL3 <= max &&
            LH3 >= min && LH3 <= max &&
            HH3 >= min && HH3 <= max &&
            HL2 >= min && HL2 <= max &&
            LH2 >= min && LH2 <= max &&
            HH2 >= min && HH2 <= max &&
            HL1 >= min && HL1 <= max &&
            LH1 >= min && LH1 <= max &&
            HH1 >= min && HH1 <= max;

        public static ComponentQuant Add(in ComponentQuant a, in ComponentQuant b) =>
            new()
            {
                HL1 = (byte)(a.HL1 + b.HL1),
                LH1 = (byte)(a.LH1 + b.LH1),
                HH1 = (byte)(a.HH1 + b.HH1),
                HL2 = (byte)(a.HL2 + b.HL2),
                LH2 = (byte)(a.LH2 + b.LH2),
                HH2 = (byte)(a.HH2 + b.HH2),
                HL3 = (byte)(a.HL3 + b.HL3),
                LH3 = (byte)(a.LH3 + b.LH3),
                HH3 = (byte)(a.HH3 + b.HH3),
                LL3 = (byte)(a.LL3 + b.LL3),
            };

        public static bool TrySub(in ComponentQuant a, in ComponentQuant b, out ComponentQuant dst)
        {
            dst = default;
            if (a.HL1 < b.HL1 || a.LH1 < b.LH1 || a.HH1 < b.HH1 ||
                a.HL2 < b.HL2 || a.LH2 < b.LH2 || a.HH2 < b.HH2 ||
                a.HL3 < b.HL3 || a.LH3 < b.LH3 || a.HH3 < b.HH3 ||
                a.LL3 < b.LL3)
            {
                return false;
            }

            dst = new ComponentQuant
            {
                HL1 = (byte)(a.HL1 - b.HL1),
                LH1 = (byte)(a.LH1 - b.LH1),
                HH1 = (byte)(a.HH1 - b.HH1),
                HL2 = (byte)(a.HL2 - b.HL2),
                LH2 = (byte)(a.LH2 - b.LH2),
                HH2 = (byte)(a.HH2 - b.HH2),
                HL3 = (byte)(a.HL3 - b.HL3),
                LH3 = (byte)(a.LH3 - b.LH3),
                HH3 = (byte)(a.HH3 - b.HH3),
                LL3 = (byte)(a.LL3 - b.LL3),
            };
            return true;
        }

        public static bool TrySubScalar(ref ComponentQuant q, byte val)
        {
            if (q.HL1 < val || q.LH1 < val || q.HH1 < val ||
                q.HL2 < val || q.LH2 < val || q.HH2 < val ||
                q.HL3 < val || q.LH3 < val || q.HH3 < val ||
                q.LL3 < val)
            {
                return false;
            }

            q.HL1 -= val;
            q.LH1 -= val;
            q.HH1 -= val;
            q.HL2 -= val;
            q.LH2 -= val;
            q.HH2 -= val;
            q.HL3 -= val;
            q.LH3 -= val;
            q.HH3 -= val;
            q.LL3 -= val;
            return true;
        }
    }

    private struct ProgressiveCodecQuant
    {
        public byte Quality;
        public ComponentQuant Y;
        public ComponentQuant Cb;
        public ComponentQuant Cr;
    }

    private sealed class ProgressiveTile
    {
        public ushort BlockType;
        public byte QuantIdxY;
        public byte QuantIdxCb;
        public byte QuantIdxCr;
        public ushort XIdx;
        public ushort YIdx;
        public byte Flags;
        public byte Quality;
        public int X;
        public int Y;
        public ushort Pass;

        public int YOff, YLen;
        public int CbOff, CbLen;
        public int CrOff, CrLen;

        public int YSrlOff, YSrlLen, YRawOff, YRawLen;
        public int CbSrlOff, CbSrlLen, CbRawOff, CbRawLen;
        public int CrSrlOff, CrSrlLen, CrRawOff, CrRawLen;

        public ComponentQuant YBitPos;
        public ComponentQuant CbBitPos;
        public ComponentQuant CrBitPos;

        public readonly short[] CurrentY = new short[4096];
        public readonly short[] CurrentCb = new short[4096];
        public readonly short[] CurrentCr = new short[4096];

        public readonly short[] SignY = new short[4096];
        public readonly short[] SignCb = new short[4096];
        public readonly short[] SignCr = new short[4096];

        public readonly byte[] Bgra = new byte[64 * 64 * 4];

        public void Inherit(ProgressiveTile previous)
        {
            Pass = previous.Pass;
            YBitPos = previous.YBitPos;
            CbBitPos = previous.CbBitPos;
            CrBitPos = previous.CrBitPos;
            previous.CurrentY.CopyTo(CurrentY, 0);
            previous.CurrentCb.CopyTo(CurrentCb, 0);
            previous.CurrentCr.CopyTo(CurrentCr, 0);
            previous.SignY.CopyTo(SignY, 0);
            previous.SignCb.CopyTo(SignCb, 0);
            previous.SignCr.CopyTo(SignCr, 0);
        }
    }

    // Different encoding contexts can split a graphics frame into a tile
    // update and a clip-only update. Share drawable pixels by surface and
    // frame, never the contexts' refinement state. The last tile wins.
    private sealed class SurfaceFrame
    {
        public uint? Id;
        public readonly Dictionary<(ushort X, ushort Y), ProgressiveTile> Tiles = [];
    }

    private sealed class ProgressiveSurfaceContext
    {
        public ushort SurfaceId;
        public int Width;
        public int Height;
        public int GridWidth;
        public int GridHeight;
        public readonly ProgressiveTile?[] Tiles;
        // A delta may start a new encoding context. Its coefficients refer to
        // the last committed version at this surface position, while refinements
        // still need the originating context's quantization and sign history.
        public readonly ProgressiveTile?[] Latest;
        public readonly SurfaceFrame Frame;

        public ProgressiveSurfaceContext(ushort surfaceId, int width, int height, ProgressiveTile?[]? latest, SurfaceFrame? frame)
        {
            SurfaceId = surfaceId;
            Width = width;
            Height = height;
            // Match progressive_surface_context_new: (width + (64 - width % 64)) / 64 (minimum +1 padding tile ok)
            GridWidth = (width + 63) / 64 + 1;
            GridHeight = (height + 63) / 64 + 1;
            int gridSize = GridWidth * GridHeight;
            Tiles = new ProgressiveTile?[gridSize];
            Latest = latest ?? new ProgressiveTile?[gridSize];
            Frame = frame ?? new SurfaceFrame();
        }

        public byte ContextFlags;
        public readonly Dictionary<int, ProgressiveTile> Pending = [];
        public ProgressiveTile GetOrCreateTile(int zIdx, bool delta = false)
        {
            var local = Pending.GetValueOrDefault(zIdx) ?? Tiles[zIdx];
            var previous = delta ? Pending.GetValueOrDefault(zIdx) ?? Latest[zIdx] : local;
            var tile = new ProgressiveTile();
            if (previous != null) tile.Inherit(previous);
            Pending[zIdx] = tile;
            return tile;
        }
    }

    private ref struct UpgradeState
    {
        public bool NonLL;
        public RfxBitStream Srl;
        public RfxBitStream Raw;
        public uint Kp;
        public int Nz;
        public bool Mode;
    }

    private readonly Dictionary<(ushort Surface, uint Context), ProgressiveSurfaceContext> _surfaces = [];
    // A surface can remain visible with no live encoding contexts between frames.
    private readonly Dictionary<ushort, (int Width, int Height, ProgressiveTile?[] Tiles, SurfaceFrame Frame)> _history = [];
    internal int ContextCount => _surfaces.Count;
    private readonly record struct Blit(ProgressiveTile Tile, HvRdpRect Rect, int SourceX, int SourceY);
    private readonly short[] _bufY = new short[4096];
    private readonly short[] _bufCb = new short[4096];
    private readonly short[] _bufCr = new short[4096];
    private readonly short[] _dwtTemp = new short[4096];

    private readonly List<(ushort X, ushort Y, ushort W, ushort H)> _regionRects = [];
    private readonly ComponentQuant[] _regionQuants = new ComponentQuant[8];
    private readonly ProgressiveCodecQuant[] _regionProgQuants = new ProgressiveCodecQuant[256];
    private readonly List<ProgressiveTile> _regionTiles = [];

    private ProgressiveCodecQuant _quantProgValFull = new() { Quality = 100 };
    private byte _contextFlags;
    private byte _state;
    private byte _numQuant;
    private byte _numProgQuant;
    private byte _regionFlags;

    public void Reset()
    {
        _surfaces.Clear();
        _history.Clear();
        _regionTiles.Clear();
        _regionRects.Clear();
        _contextFlags = 0;
        _state = 0;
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

    public bool TryDecompress(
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
        Region16 invalidRegion, uint contextId = 0)
    {
        invalidRegion.Clear();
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
        var draws = new List<Blit>();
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
                    else for (int x = 0; x < output.Length; x += 4) input.Slice(x, 3).CopyTo(output[x..]);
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
            return true;
        }
        finally
        {
            if (surface.Frame.Id is null) surface.Frame.Tiles.Clear();
            surface.Pending.Clear();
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

                    int zIdx = yIdx * surface.GridWidth + xIdx;
                    ProgressiveTile tile = surface.GetOrCreateTile(zIdx, (flags & RfxTileDifference) != 0);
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

                    int zIdx = yIdx * surface.GridWidth + xIdx;
                    ProgressiveTile tile = surface.GetOrCreateTile(zIdx);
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
            bool ok = tile.BlockType == WbtTileUpgrade
                ? DecompressTileUpgrade(fullStream, tile)
                : DecompressTileFirst(fullStream, tile);
            if (!ok)
                return false;
        }

        return true;
    }
}

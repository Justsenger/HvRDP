namespace HvRDP.Codecs;

internal sealed partial class ProgressiveDecoder
{
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _workers?.Dispose();
            ResetCore();
            _free.Clear();
        }
    }

    public void Reset()
    {
        lock (_gate) ResetCore();
    }

    private void ResetCore()
    {
        Finish();
        foreach (var context in _surfaces.Values) ReleaseAll(context.Tiles);
        foreach (var history in _history.Values) ReleaseAll(history.Tiles);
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
        lock (_gate)
        {
            if (_prepared?.SurfaceId == surfaceId) Finish();
            RemoveSurface(surfaceId);
        }
    }

    private void RemoveSurface(ushort surfaceId)
    {
        if (_history.Remove(surfaceId, out var history)) ReleaseAll(history.Tiles);
        foreach (var key in _surfaces.Keys.Where(k => k.Surface == surfaceId).ToArray())
            RemoveContext(key.Surface, key.Context);
    }

    public void DeleteEncodingContext(ushort surfaceId, uint contextId)
    {
        lock (_gate)
        {
            if (_prepared?.SurfaceId == surfaceId && _contextId == contextId) Finish();
            RemoveContext(surfaceId, contextId);
        }
    }

    private void RemoveContext(ushort surfaceId, uint contextId)
    {
        if (_surfaces.Remove((surfaceId, contextId), out var context)) ReleaseAll(context.Tiles);
    }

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

    // The transaction owns every new version until all blits have finished.
    // Committed tiles have separate owners in Latest and the encoding context.
    // Frame coordinates borrow from Latest or this transaction. A failed
    // packet invalidates the clip list but leaves both coefficient grids intact.
    private readonly List<ProgressiveTile> _rented = [];
    private readonly Stack<ProgressiveTile> _free = [];
    private const int MaxFreeTiles = 1024; // 64 MiB of reusable array payload per decoder.

    private ProgressiveTile RentTile()
    {
        if (!_free.TryPop(out var tile)) tile = new();
        tile.Owners = 1;
        _rented.Add(tile);
        return tile;
    }

    private void Release(ProgressiveTile? tile)
    {
        if (tile != null && --tile.Owners == 0 && _free.Count < MaxFreeTiles)
            _free.Push(tile);
    }

    private void ReleaseAll(ProgressiveTile?[] tiles)
    {
        foreach (var tile in tiles) Release(tile);
    }

    private sealed class ProgressiveTile
    {
        public int Owners;
        public ProgressiveTile? Base;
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

        public void InheritUpgrade(ProgressiveTile previous)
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
        public void AttachTile(int zIdx, ProgressiveTile tile, bool delta = false)
        {
            bool upgrade = tile.BlockType == WbtTileUpgrade;
            if (delta || upgrade)
            {
                var previous = Pending.GetValueOrDefault(zIdx) ?? (delta ? Latest[zIdx] : Tiles[zIdx]);
                if (previous != null)
                    tile.Base = previous;
                else
                {
                    // A delta with no base starts at zero. An orphan upgrade must
                    // fail the same bit-position checks as a fresh tile.
                    tile.Pass = 0;
                    tile.YBitPos = tile.CbBitPos = tile.CrBitPos = default;
                }
            }
            Pending[zIdx] = tile;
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

    private readonly record struct Blit(ProgressiveTile Tile, HvRdpRect Rect, int SourceX, int SourceY);
}

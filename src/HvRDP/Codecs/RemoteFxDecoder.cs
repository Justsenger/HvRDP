using System.Buffers;
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace HvRDP.Codecs;

/// <summary>
/// Classic RemoteFX (/ <c>CAVIDEO</c> / <c>SurfaceBits</c> codecId 3 &amp; 4) stateful decoder
/// with <c>RLGR1</c>/<c>RLGR3</c> support and exact <see cref="Region16"/> non-rectangular tile clipping.
/// </summary>
internal sealed class RemoteFxDecoder
{
    private const uint WfMagic = 0xCACCACCAu;
    private const ushort WfVersion10 = 0x0100;

    private const ushort WbtSync = 0xCCC0;
    private const ushort WbtCodecVersions = 0xCCC1;
    private const ushort WbtChannels = 0xCCC2;
    private const ushort WbtContext = 0xCCC3;
    private const ushort WbtFrameBegin = 0xCCC4;
    private const ushort WbtFrameEnd = 0xCCC5;
    private const ushort WbtRegion = 0xCCC6;
    private const ushort WbtExtension = 0xCCC7;

    private const ushort CbtRegion = 0xCAC1;
    private const ushort CbtTileset = 0xCAC2;
    private const ushort CbtTile = 0xCAC3;

    private const byte DecodedSync = 0x01;
    private const byte DecodedVersions = 0x02;
    private const byte DecodedChannels = 0x04;
    private const byte DecodedContext = 0x08;
    private const byte DecodedAllHeaders = DecodedSync | DecodedVersions | DecodedChannels | DecodedContext;

    private sealed class DecodedTile
    {
        public int X;
        public int Y;
        public readonly byte[] Bgra = new byte[64 * 64 * 4];
    }

    private readonly short[] _compY = new short[4096];
    private readonly short[] _compCb = new short[4096];
    private readonly short[] _compCr = new short[4096];
    private readonly short[] _dwtTemp = new short[4096];
    private readonly List<DecodedTile> _tilePool = [];
    private readonly List<(ushort X, ushort Y, ushort W, ushort H)> _rects = [];

    private byte _decodedHeaders;
    private ushort _channelWidth;
    private ushort _channelHeight;
    private RlgrMode _mode = RlgrMode.Rlgr1;
    private ushort _expectedDataBlock = WbtFrameBegin;
    private byte[] _quants = [];

    public void Reset()
    {
        _decodedHeaders = 0;
        _channelWidth = 0;
        _channelHeight = 0;
        _mode = RlgrMode.Rlgr1;
        _expectedDataBlock = WbtFrameBegin;
    }

    public bool TryDecode(
        ReadOnlySpan<byte> src,
        Span<byte> dst,
        int dstStride,
        bool dstHasAlpha,
        int dstWidth,
        int dstHeight,
        int destLeft,
        int destTop,
        Region16 invalidRegion)
    {
        var prior = (_decodedHeaders, _channelWidth, _channelHeight, _mode);
        if (DecodeFrames(src, dst, dstStride, dstHasAlpha, dstWidth, dstHeight, destLeft, destTop, invalidRegion))
            return true;
        (_decodedHeaders, _channelWidth, _channelHeight, _mode) = prior;
        _expectedDataBlock = WbtFrameBegin;
        invalidRegion.Clear();
        return false;
    }

    private bool DecodeFrames(ReadOnlySpan<byte> src, Span<byte> dst, int dstStride, bool dstHasAlpha,
        int dstWidth, int dstHeight, int destLeft, int destTop, Region16 invalidRegion)
    {
        invalidRegion.Clear();
        if (src.IsEmpty || dst.IsEmpty)
            return false;
        if (destLeft < 0 || destTop < 0 || destLeft > ushort.MaxValue || destTop > ushort.MaxValue)
            return false;
        if (dstWidth <= 0 || dstHeight <= 0 || dstWidth > ushort.MaxValue || dstHeight > ushort.MaxValue)
            return false;

        _rects.Clear();
        int activeTiles = 0;
        int pos = 0;

        while (src.Length - pos >= 6)
        {
            ushort blockType = BinaryPrimitives.ReadUInt16LittleEndian(src.Slice(pos, 2));
            uint blockLen = BinaryPrimitives.ReadUInt32LittleEndian(src.Slice(pos + 2, 4));
            if (blockLen < 6 || blockLen > (uint)(src.Length - pos))
                return false;

            if (blockType > WbtContext && _decodedHeaders != DecodedAllHeaders)
                return false;

            int extraHdr = 0;
            if (blockType is >= WbtContext and <= WbtExtension)
            {
                if (blockLen < 8)
                    return false;
                byte codecId = src[pos + 6];
                byte channelId = src[pos + 7];
                if (codecId != 0x01)
                    return false;
                if (blockType == WbtContext ? channelId != 0xFF : channelId != 0x00)
                    return false;
                extraHdr = 2;
            }

            ReadOnlySpan<byte> sub = src.Slice(pos + 6 + extraHdr, (int)blockLen - 6 - extraHdr);
            pos += (int)blockLen;

            switch (blockType)
            {
                case WbtSync:
                {
                    _decodedHeaders = (byte)(_decodedHeaders & ~DecodedSync);
                    if (sub.Length < 6)
                        return false;
                    if (BinaryPrimitives.ReadUInt32LittleEndian(sub[0..4]) != WfMagic ||
                        BinaryPrimitives.ReadUInt16LittleEndian(sub[4..6]) != WfVersion10)
                    {
                        return false;
                    }
                    _decodedHeaders |= DecodedSync;
                    break;
                }

                case WbtCodecVersions:
                {
                    _decodedHeaders = (byte)(_decodedHeaders & ~DecodedVersions);
                    if (sub.Length < 4 || sub[0] != 1 || sub[1] != 1 ||
                        BinaryPrimitives.ReadUInt16LittleEndian(sub[2..4]) != WfVersion10)
                    {
                        return false;
                    }
                    _decodedHeaders |= DecodedVersions;
                    break;
                }

                case WbtChannels:
                {
                    _decodedHeaders = (byte)(_decodedHeaders & ~DecodedChannels);
                    if (sub.Length < 1)
                        return false;
                    byte numChannels = sub[0];
                    if (numChannels < 1 || sub.Length < 1 + numChannels * 5)
                        return false;
                    if (sub[1] != 0x00)
                        return false;
                    _channelWidth = BinaryPrimitives.ReadUInt16LittleEndian(sub[2..4]);
                    _channelHeight = BinaryPrimitives.ReadUInt16LittleEndian(sub[4..6]);
                    if (_channelWidth == 0 || _channelHeight == 0)
                        return false;
                    _decodedHeaders |= DecodedChannels;
                    break;
                }

                case WbtContext:
                {
                    _decodedHeaders = (byte)(_decodedHeaders & ~DecodedContext);
                    if (sub.Length < 5)
                        return false;
                    ushort properties = BinaryPrimitives.ReadUInt16LittleEndian(sub[3..5]);
                    uint entropy = (uint)((properties & 0x1E00) >> 9);
                    _mode = entropy switch
                    {
                        0x01 => RlgrMode.Rlgr1,
                        0x04 => RlgrMode.Rlgr3,
                        _ => 0,
                    };
                    if (_mode == 0)
                        return false;
                    _decodedHeaders |= DecodedContext;
                    break;
                }

                case WbtFrameBegin:
                {
                    if (_expectedDataBlock != WbtFrameBegin || sub.Length < 6)
                        return false;
                    _expectedDataBlock = WbtRegion;
                    break;
                }

                case WbtRegion:
                {
                    if (_expectedDataBlock != WbtRegion || sub.Length < 3)
                        return false;
                    _expectedDataBlock = WbtExtension;
                    _rects.Clear();

                    ushort numRects = BinaryPrimitives.ReadUInt16LittleEndian(sub[1..3]);
                    if (numRects == 0)
                    {
                        _rects.Add((0, 0, _channelWidth, _channelHeight));
                        break;
                    }

                    if (sub.Length < 3 + numRects * 8 + 4)
                        return false;

                    int rOff = 3;
                    for (int i = 0; i < numRects; i++)
                    {
                        ushort rx = BinaryPrimitives.ReadUInt16LittleEndian(sub.Slice(rOff, 2));
                        ushort ry = BinaryPrimitives.ReadUInt16LittleEndian(sub.Slice(rOff + 2, 2));
                        ushort rw = BinaryPrimitives.ReadUInt16LittleEndian(sub.Slice(rOff + 4, 2));
                        ushort rh = BinaryPrimitives.ReadUInt16LittleEndian(sub.Slice(rOff + 6, 2));
                        _rects.Add((rx, ry, rw, rh));
                        rOff += 8;
                    }

                    ushort regionType = BinaryPrimitives.ReadUInt16LittleEndian(sub.Slice(rOff, 2));
                    ushort numTileSets = BinaryPrimitives.ReadUInt16LittleEndian(sub.Slice(rOff + 2, 2));
                    if (regionType == CbtRegion && numTileSets != 1)
                        return false;
                    break;
                }

                case WbtExtension:
                {
                    if (_expectedDataBlock != WbtExtension || sub.Length < 14)
                        return false;
                    _expectedDataBlock = WbtFrameEnd;

                    if (BinaryPrimitives.ReadUInt16LittleEndian(sub[0..2]) != CbtTileset)
                        return false;

                    byte numQuant = sub[6];
                    if (numQuant < 1)
                        return false;

                    ushort numTiles = BinaryPrimitives.ReadUInt16LittleEndian(sub[8..10]);
                    if (numTiles == 0)
                        break;

                    uint tilesDataSize = BinaryPrimitives.ReadUInt32LittleEndian(sub[10..14]);
                    int qEnd = 14 + numQuant * 5;
                    if (sub.Length < qEnd || (uint)(sub.Length - qEnd) < tilesDataSize)
                        return false;

                    int quantCount = numQuant * 10;
                    if (_quants.Length < quantCount)
                        _quants = new byte[quantCount];

                    int qPos = 14;
                    for (int q = 0; q < numQuant; q++)
                    {
                        for (int b = 0; b < 5; b++)
                        {
                            byte v = sub[qPos++];
                            byte lo = (byte)(v & 0x0F);
                            byte hi = (byte)(v >> 4);
                            if (lo < 1 || hi < 1)
                                return false;
                            _quants[q * 10 + b * 2] = lo;
                            _quants[q * 10 + b * 2 + 1] = hi;
                        }
                    }

                    if (numTiles > 16384)
                        return false;

                    int tPos = qEnd;
                    activeTiles = 0;
                    for (int t = 0; t < numTiles; t++)
                    {
                        if (sub.Length - tPos < 19)
                            return false;

                        ushort tType = BinaryPrimitives.ReadUInt16LittleEndian(sub.Slice(tPos, 2));
                        uint tLen = BinaryPrimitives.ReadUInt32LittleEndian(sub.Slice(tPos + 2, 4));
                        if (tType != CbtTile || tLen < 19 || tLen > (uint)(sub.Length - tPos))
                            return false;

                        ReadOnlySpan<byte> ts = sub.Slice(tPos + 6, (int)tLen - 6);
                        tPos += (int)tLen;

                        byte qY = ts[0];
                        byte qCb = ts[1];
                        byte qCr = ts[2];
                        if (qY >= numQuant || qCb >= numQuant || qCr >= numQuant)
                            return false;

                        ushort xIdx = BinaryPrimitives.ReadUInt16LittleEndian(ts[3..5]);
                        ushort yIdx = BinaryPrimitives.ReadUInt16LittleEndian(ts[5..7]);
                        ushort yLen = BinaryPrimitives.ReadUInt16LittleEndian(ts[7..9]);
                        ushort cbLen = BinaryPrimitives.ReadUInt16LittleEndian(ts[9..11]);
                        ushort crLen = BinaryPrimitives.ReadUInt16LittleEndian(ts[11..13]);

                        if (13 + yLen + cbLen + crLen > ts.Length)
                            return false;

                        if (!DecodeClassicComponent(ts.Slice(13, yLen), _quants.AsSpan(qY * 10, 10), _compY) ||
                            !DecodeClassicComponent(ts.Slice(13 + yLen, cbLen), _quants.AsSpan(qCb * 10, 10), _compCb) ||
                            !DecodeClassicComponent(ts.Slice(13 + yLen + cbLen, crLen), _quants.AsSpan(qCr * 10, 10), _compCr))
                        {
                            return false;
                        }

                        while (_tilePool.Count <= activeTiles)
                            _tilePool.Add(new DecodedTile());

                        DecodedTile dt = _tilePool[activeTiles++];
                        dt.X = xIdx * 64;
                        dt.Y = yIdx * 64;
                        RfxMathPrimitives.YCbCrToBgra64x64(_compY, _compCb, _compCr, dt.Bgra);
                    }
                    break;
                }

                case WbtFrameEnd:
                {
                    if (_expectedDataBlock != WbtFrameEnd)
                        return false;
                    _expectedDataBlock = WbtFrameBegin;
                    if (!BlitFrame(dst, dstStride, dstHasAlpha, dstWidth, dstHeight, destLeft, destTop, invalidRegion, activeTiles))
                        return false;
                    activeTiles = 0;
                    break;
                }

                default:
                    return false;
            }
        }

        return pos == src.Length && _expectedDataBlock == WbtFrameBegin;
    }

    private bool BlitFrame(Span<byte> dst, int dstStride, bool dstHasAlpha, int dstWidth, int dstHeight,
        int destLeft, int destTop, Region16 invalidRegion, int activeTiles)
    {
        // Clip decoded tiles against Region16(rects) and blit into dst without touching gap pixels.
        var clippingRects = new Region16();
        for (int i = 0; i < _rects.Count; i++)
        {
            var (rx, ry, rw, rh) = _rects[i];
            int cl = Math.Min(destLeft + rx, dstWidth);
            int ct = Math.Min(destTop + ry, dstHeight);
            long cr = (long)cl + rw;
            long cb = (long)ct + rh;
            if (cr > ushort.MaxValue || cb > ushort.MaxValue)
                return false;

            int ir = (int)Math.Min(cr, dstWidth);
            int ib = (int)Math.Min(cb, dstHeight);
            if (ir > cl && ib > ct)
                clippingRects.UnionRect(new HvRdpRect(cl, ct, ir, ib));
        }

        var tileClip = new Region16();
        for (int i = 0; i < activeTiles; i++)
        {
            DecodedTile dt = _tilePool[i];
            long tl = (long)destLeft + dt.X;
            long tt = (long)destTop + dt.Y;
            if (tl > ushort.MaxValue || tt > ushort.MaxValue)
                return false;

            var tileRect = new HvRdpRect((int)tl, (int)tt, (int)tl + 64, (int)tt + 64);
            clippingRects.IntersectRect(tileRect, tileClip);
            ReadOnlySpan<HvRdpRect> clipped = tileClip.Rectangles;

            for (int j = 0; j < clipped.Length; j++)
            {
                HvRdpRect cur = clipped[j];
                int nXSrc = cur.Left - tileRect.Left;
                int nYSrc = cur.Top - tileRect.Top;
                int w = cur.Width;
                int h = cur.Height;

                if (!CheckedRect.TryComputeBufferWindow(cur.Left, cur.Top, w, h, dstStride, dst.Length, out _, out _))
                    return false;

                int rowBytes = w * 4;
                for (int y = 0; y < h; y++)
                {
                    var input = dt.Bgra.AsSpan((nYSrc + y) * 256 + nXSrc * 4, rowBytes);
                    var output = dst.Slice((cur.Top + y) * dstStride + cur.Left * 4, rowBytes);
                    if (!dstHasAlpha) input.CopyTo(output);
                    else for (int x = 0; x < rowBytes; x += 4) input.Slice(x, 3).CopyTo(output[x..]);
                }

                invalidRegion.UnionRect(cur);
            }
        }

        return true;
    }

    private bool DecodeClassicComponent(ReadOnlySpan<byte> data, ReadOnlySpan<byte> quants, Span<short> buffer)
    {
        if (!RlgrDecoder.TryDecode(_mode, data, buffer))
            return false;

        RfxMathPrimitives.DifferentialDecode(buffer.Slice(4032, 64));

        // Subband quantization nibble order:
        // [0]=LL3, [1]=LH3, [2]=HL3, [3]=HH3, [4]=LH2, [5]=HL2, [6]=HH2, [7]=LH1, [8]=HL1, [9]=HH1
        RfxMathPrimitives.LeftShiftInPlace(buffer.Slice(0, 1024), quants[8] - 1);    // HL1
        RfxMathPrimitives.LeftShiftInPlace(buffer.Slice(1024, 1024), quants[7] - 1); // LH1
        RfxMathPrimitives.LeftShiftInPlace(buffer.Slice(2048, 1024), quants[9] - 1); // HH1
        RfxMathPrimitives.LeftShiftInPlace(buffer.Slice(3072, 256), quants[5] - 1);  // HL2
        RfxMathPrimitives.LeftShiftInPlace(buffer.Slice(3328, 256), quants[4] - 1);  // LH2
        RfxMathPrimitives.LeftShiftInPlace(buffer.Slice(3584, 256), quants[6] - 1);  // HH2
        RfxMathPrimitives.LeftShiftInPlace(buffer.Slice(3840, 64), quants[2] - 1);   // HL3
        RfxMathPrimitives.LeftShiftInPlace(buffer.Slice(3904, 64), quants[1] - 1);   // LH3
        RfxMathPrimitives.LeftShiftInPlace(buffer.Slice(3968, 64), quants[3] - 1);   // HH3
        RfxMathPrimitives.LeftShiftInPlace(buffer.Slice(4032, 64), quants[0] - 1);   // LL3

        RfxMathPrimitives.Dwt2DDecodeStandard(buffer, _dwtTemp);
        return true;
    }
}

using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace HvRDP.Codecs;

/// <summary>
/// Pure C# ClearCodec 3-layer stateful decoder (<c>MS-RDPEGFX §2.2.4.1</c>) with 32,768-slot V-Bar cache,
/// 16,384-slot Short V-Bar cache, 4,000-slot Glyph cache (with upstream PR #14737 destination-bounds clamping),
/// and <c>Raw</c> / <c>NSCodec</c> / <c>RLEX</c> subcodecs matching FreeRDP <c>clear.c</c> byte-for-byte.
/// </summary>
internal sealed class ClearCodecDecoder
{
    private const byte FlagGlyphIndex = 0x01;
    private const byte FlagGlyphHit = 0x02;
    private const byte FlagCacheReset = 0x04;

    private const int GlyphCacheSize = 4000;
    private const int VBarCacheSize = 32768;
    private const int ShortVBarCacheSize = 16384;
    private const int MaxBandHeight = 52;
    private const int MaxGlyphPixels = 1024 * 1024;

    private struct GlyphEntry
    {
        public int Count;
        public byte[]? Pixels; // BGRA32 (4 bytes/pixel)
    }

    private struct VBarEntry
    {
        public int Count;
        public byte[]? Pixels; // BGRA32 (4 bytes/pixel)
    }

    private GlyphEntry[] _glyphCache = new GlyphEntry[GlyphCacheSize];
    private VBarEntry[] _vBarStorage = new VBarEntry[VBarCacheSize];
    private VBarEntry[] _shortVBarStorage = new VBarEntry[ShortVBarCacheSize];
    private readonly Dictionary<int, VBarEntry> _undo = [];
    private bool _started;

    private void SaveBar(int index, bool small)
    {
        var entries = small ? _shortVBarStorage : _vBarStorage;
        if (_undo.TryAdd(small ? ~index : index, entries[index]))
            entries[index] = default;
    }
    private readonly NsCodecDecoder _nsc = new();
    private byte[] _residualScratch = [];
    private uint _seqNumber;
    private bool _firstAfterQualityConfirm;
    private int _vBarCursor;
    private int _shortVBarCursor;

    public void OnQualityConfirmed() => _firstAfterQualityConfirm = true;

    public void Reset()
    {
        _started = _firstAfterQualityConfirm = false;
        _seqNumber = 0;
        _vBarCursor = 0;
        _shortVBarCursor = 0;
        Array.Clear(_glyphCache);
        Array.Clear(_vBarStorage);
        Array.Clear(_shortVBarStorage);
    }

    public static bool NeedsExistingPixels(ReadOnlySpan<byte> data, int cmdWidth, int cmdHeight, HvRdpRect clampedDest)
    {
        int crW = clampedDest.Width;
        int crH = clampedDest.Height;
        if (data.Length < 2 || cmdWidth < crW || cmdHeight < crH)
            return true;

        byte flags = data[0];
        if ((flags & (FlagGlyphIndex | FlagGlyphHit)) == (FlagGlyphIndex | FlagGlyphHit))
            return false;

        int off = (flags & FlagGlyphIndex) != 0 ? 4 : 2;
        if (data.Length < off + 12)
            return true;

        uint residualByteCount = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(off, 4));
        return residualByteCount == 0u;
    }

    public bool TryDecompress(
        ReadOnlySpan<byte> src,
        int width,
        int height,
        Span<byte> dst,
        int dstStride,
        bool dstHasAlpha,
        int dstX,
        int dstY,
        int dstWidth,
        int dstHeight)
    {
        if (src.Length < 2 || dst.IsEmpty)
            return false;
        if (width <= 0 || height <= 0 || width > 0xFFFF || height > 0xFFFF)
            return false;
        if (dstWidth <= 0 || dstHeight <= 0 || dstX < 0 || dstY < 0 || dstX > dstWidth || dstY > dstHeight)
            return false;

        byte sequence = src[1];
        bool restart = _firstAfterQualityConfirm && sequence == 0;
        if (!restart && _started && sequence != _seqNumber) return false;

        var old = (_glyphCache, _vBarStorage, _shortVBarStorage, _vBarCursor, _shortVBarCursor);
        if (restart)
        {
            _glyphCache = new GlyphEntry[GlyphCacheSize];
            _vBarStorage = new VBarEntry[VBarCacheSize];
            _shortVBarStorage = new VBarEntry[ShortVBarCacheSize];
            _vBarCursor = _shortVBarCursor = 0;
        }
        bool committed = false;
        try
        {
            if (!DecodePacket(src, width, height, dst, dstStride, dstHasAlpha, dstX, dstY, dstWidth, dstHeight))
                return false;
            _seqNumber = (uint)((sequence + 1) & 255);
            _started = committed = true;
            if (restart) _firstAfterQualityConfirm = false;
            return true;
        }
        finally
        {
            if (!committed)
            {
                foreach (var (slot, entry) in _undo)
                {
                    if (slot < 0) _shortVBarStorage[~slot] = entry;
                    else _vBarStorage[slot] = entry;
                }
                (_glyphCache, _vBarStorage, _shortVBarStorage, _vBarCursor, _shortVBarCursor) = old;
            }
            _undo.Clear();
        }
    }

    private bool DecodePacket(ReadOnlySpan<byte> src, int width, int height, Span<byte> dst,
        int dstStride, bool dstHasAlpha, int dstX, int dstY, int dstWidth, int dstHeight)
    {
        int pos = 2;
        byte glyphFlags = src[0];
        if ((glyphFlags & FlagCacheReset) != 0)
        {
            // Match clear_reset_vbar_storage(clear, FALSE): reset cursors while keeping allocated dummy buffers if referenced.
            _vBarCursor = 0;
            _shortVBarCursor = 0;
        }

        if ((glyphFlags & FlagGlyphHit) != 0 && (glyphFlags & FlagGlyphIndex) == 0)
            return false;

        int populateGlyphIndex = -1;
        if ((glyphFlags & FlagGlyphIndex) != 0)
        {
            long glyphPixelsLong = (long)width * height;
            if (glyphPixelsLong <= 0 || glyphPixelsLong > MaxGlyphPixels)
                return false;
            if (src.Length - pos < 2)
                return false;

            ushort glyphIndex = BinaryPrimitives.ReadUInt16LittleEndian(src.Slice(pos, 2));
            pos += 2;
            if (glyphIndex >= GlyphCacheSize)
                return false;

            int glyphPixels = (int)glyphPixelsLong;
            if ((glyphFlags & FlagGlyphHit) != 0)
            {
                ref GlyphEntry hit = ref _glyphCache[glyphIndex];
                if (hit.Pixels is null || glyphPixels > hit.Count)
                    return false;

                CopyBgraClampedKeepDstAlpha(
                    hit.Pixels.AsSpan(0, glyphPixels * 4),
                    width * 4,
                    width,
                    height,
                    dst,
                    dstStride,
                    dstHasAlpha,
                    dstX,
                    dstY,
                    dstWidth,
                    dstHeight);
            }
            else
            {
                populateGlyphIndex = glyphIndex;
            }
        }

        if (src.Length - pos < 12)
        {
            const byte hitMask = FlagGlyphHit | FlagGlyphIndex;
            return (glyphFlags & hitMask) == hitMask;
        }

        uint residualByteCount = BinaryPrimitives.ReadUInt32LittleEndian(src.Slice(pos, 4));
        uint bandsByteCount = BinaryPrimitives.ReadUInt32LittleEndian(src.Slice(pos + 4, 4));
        uint subcodecByteCount = BinaryPrimitives.ReadUInt32LittleEndian(src.Slice(pos + 8, 4));
        pos += 12;

        if ((ulong)residualByteCount + bandsByteCount + subcodecByteCount > (ulong)(src.Length - pos))
            return false;

        if (residualByteCount > 0)
        {
            if (!DecompressResidual(
                src.Slice(pos, (int)residualByteCount),
                width,
                height,
                dst,
                dstStride,
                dstHasAlpha,
                dstX,
                dstY,
                dstWidth,
                dstHeight))
            {
                return false;
            }
            pos += (int)residualByteCount;
        }

        if (bandsByteCount > 0)
        {
            if (!DecompressBands(
                src.Slice(pos, (int)bandsByteCount),
                width,
                height,
                dst,
                dstStride, dstHasAlpha,
                dstX,
                dstY,
                dstWidth,
                dstHeight))
            {
                return false;
            }
            pos += (int)bandsByteCount;
        }

        if (subcodecByteCount > 0)
        {
            if (!DecompressSubcodecs(
                src.Slice(pos, (int)subcodecByteCount),
                width,
                height,
                dst,
                dstStride,
                dstHasAlpha,
                dstX,
                dstY,
                dstWidth,
                dstHeight))
            {
                return false;
            }
            pos += (int)subcodecByteCount;
        }

        if (populateGlyphIndex >= 0)
        {
            var slot = new GlyphEntry { Pixels = new byte[width * height * 4] };

            int glyphStep = width * 4;
            int copyW = Math.Min(width, dstWidth);
            if (dstX > dstWidth)
                copyW = 0;
            else if (dstX + copyW > dstWidth)
                copyW = dstWidth - dstX;

            int copyH = Math.Min(height, dstHeight);
            if (dstY > dstHeight)
                copyH = 0;
            else if (dstY + copyH > dstHeight)
                copyH = dstHeight - dstY;

            slot.Pixels.AsSpan(0, width * height * 4).Clear();
            if (copyW > 0 && copyH > 0)
            {
                if (!CheckedRect.TryComputeBufferWindow(dstX, dstY, copyW, copyH, dstStride, dst.Length, out _, out _))
                    return false;

                int rowBytes = copyW * 4;
                for (int y = 0; y < copyH; y++)
                {
                    dst.Slice((dstY + y) * dstStride + dstX * 4, rowBytes)
                       .CopyTo(slot.Pixels.AsSpan(y * glyphStep, rowBytes));
                }
            }

            slot.Count = copyW * copyH;
            _glyphCache[populateGlyphIndex] = slot;
        }

        return true;
    }

    private bool DecompressResidual(
        ReadOnlySpan<byte> residual,
        int width,
        int height,
        Span<byte> dst,
        int dstStride,
        bool dstHasAlpha,
        int dstX,
        int dstY,
        int dstWidth,
        int dstHeight)
    {
        long pixelCountLong = (long)width * height;
        if (pixelCountLong <= 0 || pixelCountLong > HvRdpLimits.MaxFrameBufferBytes / 4)
            return false;

        int pixelCount = (int)pixelCountLong;
        int neededBytes = pixelCount * 4;
        if (_residualScratch.Length < neededBytes)
            _residualScratch = new byte[neededBytes];

        Span<uint> tempPixels = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(_residualScratch.AsSpan(0, neededBytes));
        int pos = 0;
        int pixelIndex = 0;

        while (pos < residual.Length)
        {
            if (residual.Length - pos < 4)
                return false;

            byte b = residual[pos];
            byte g = residual[pos + 1];
            byte r = residual[pos + 2];
            uint runLen = residual[pos + 3];
            pos += 4;

            if (runLen >= 0xFF)
            {
                if (residual.Length - pos < 2)
                    return false;
                runLen = BinaryPrimitives.ReadUInt16LittleEndian(residual.Slice(pos, 2));
                pos += 2;

                if (runLen >= 0xFFFF)
                {
                    if (residual.Length - pos < 4)
                        return false;
                    runLen = BinaryPrimitives.ReadUInt32LittleEndian(residual.Slice(pos, 4));
                    pos += 4;
                }
            }

            if (pixelIndex >= pixelCount || runLen > (uint)(pixelCount - pixelIndex))
                return false;

            uint packed = 0xFF000000u | ((uint)r << 16) | ((uint)g << 8) | b;
            int count = (int)runLen;
            tempPixels.Slice(pixelIndex, count).Fill(packed);
            pixelIndex += count;
        }

        if (pixelIndex != pixelCount)
            return false;

        CopyBgraClampedKeepDstAlpha(
            _residualScratch.AsSpan(0, neededBytes),
            width * 4,
            width,
            height,
            dst,
            dstStride,
            dstHasAlpha,
            dstX,
            dstY,
            dstWidth,
            dstHeight);
        return true;
    }

    private bool DecompressBands(
        ReadOnlySpan<byte> bands,
        int width,
        int height,
        Span<byte> dst,
        int dstStride, bool dstHasAlpha,
        int dstX,
        int dstY,
        int dstWidth,
        int dstHeight)
    {
        int pos = 0;
        while (pos < bands.Length)
        {
            if (bands.Length - pos < 11)
                return false;

            ushort xStart = BinaryPrimitives.ReadUInt16LittleEndian(bands.Slice(pos, 2));
            ushort xEnd = BinaryPrimitives.ReadUInt16LittleEndian(bands.Slice(pos + 2, 2));
            ushort yStart = BinaryPrimitives.ReadUInt16LittleEndian(bands.Slice(pos + 4, 2));
            ushort yEnd = BinaryPrimitives.ReadUInt16LittleEndian(bands.Slice(pos + 6, 2));
            byte cb = bands[pos + 8];
            byte cg = bands[pos + 9];
            byte cr = bands[pos + 10];
            pos += 11;

            if (xEnd < xStart || yEnd < yStart)
                return false;

            int vBarHeight = (yEnd - yStart) + 1;
            if (vBarHeight > MaxBandHeight)
                return false;

            int vBarCount = (xEnd - xStart) + 1;
            for (int i = 0; i < vBarCount; i++)
            {
                if (bands.Length - pos < 2)
                    return false;

                ushort vBarHeader = BinaryPrimitives.ReadUInt16LittleEndian(bands.Slice(pos, 2));
                pos += 2;

                int shortIndex = -1;
                int vBarIndex = -1;
                int vBarYOn = 0;
                int vBarShortPixelCount = 0;
                bool vBarUpdate = false;

                if ((vBarHeader & 0xC000) == 0x4000) // SHORT_VBAR_CACHE_HIT
                {
                    shortIndex = vBarHeader & 0x3FFF;
                    if (bands.Length - pos < 1)
                        return false;
                    vBarYOn = bands[pos++];
                    vBarShortPixelCount = _shortVBarStorage[shortIndex].Count;
                    vBarUpdate = true;
                }
                else if ((vBarHeader & 0xC000) == 0x0000) // SHORT_VBAR_CACHE_MISS
                {
                    vBarYOn = vBarHeader & 0xFF;
                    int vBarYOff = (vBarHeader >> 8) & 0x3F;
                    if (vBarYOff < vBarYOn)
                        return false;

                    vBarShortPixelCount = vBarYOff - vBarYOn;
                    if (vBarShortPixelCount > MaxBandHeight)
                        return false;
                    if (bands.Length - pos < vBarShortPixelCount * 3)
                        return false;

                    shortIndex = _shortVBarCursor;
                    SaveBar(shortIndex, true);
                    ref VBarEntry shortEntry = ref _shortVBarStorage[shortIndex];
                    EnsureVBarCapacity(ref shortEntry, vBarShortPixelCount);
                    shortEntry.Count = vBarShortPixelCount;

                    Span<byte> sp = shortEntry.Pixels!;
                    for (int y = 0; y < vBarShortPixelCount; y++)
                    {
                        sp[y * 4 + 0] = bands[pos];
                        sp[y * 4 + 1] = bands[pos + 1];
                        sp[y * 4 + 2] = bands[pos + 2];
                        sp[y * 4 + 3] = 0xFF;
                        pos += 3;
                    }

                    _shortVBarCursor = (_shortVBarCursor + 1) % ShortVBarCacheSize;
                    vBarUpdate = true;
                }
                else if ((vBarHeader & 0x8000) == 0x8000) // VBAR_CACHE_HIT
                {
                    vBarIndex = vBarHeader & 0x7FFF;
                    ref VBarEntry hitEntry = ref _vBarStorage[vBarIndex];
                    if (hitEntry.Pixels is null || hitEntry.Pixels.Length == 0)
                    {
                        SaveBar(vBarIndex, false);
                        EnsureVBarCapacity(ref hitEntry, vBarHeight);
                        hitEntry.Count = vBarHeight;
                    }
                }
                else
                {
                    return false;
                }

                if (vBarUpdate)
                {
                    vBarIndex = _vBarCursor;
                    SaveBar(vBarIndex, false);
                    ref VBarEntry entry = ref _vBarStorage[vBarIndex];
                    EnsureVBarCapacity(ref entry, vBarHeight);
                    entry.Count = vBarHeight;

                    Span<byte> ep = entry.Pixels!;
                    int writeRow = 0;

                    int topBkg = Math.Min(vBarYOn, vBarHeight);
                    for (int k = 0; k < topBkg; k++)
                    {
                        WriteBgra(ep, writeRow * 4, cb, cg, cr);
                        writeRow++;
                    }

                    int midCount = vBarShortPixelCount;
                    if (vBarYOn + midCount > vBarHeight)
                        midCount = vBarHeight > vBarYOn ? (vBarHeight - vBarYOn) : 0;

                    if (midCount > 0)
                    {
                        ref VBarEntry shortEntry = ref _shortVBarStorage[shortIndex];
                        if (midCount > shortEntry.Count || shortEntry.Pixels is null)
                            return false;

                        shortEntry.Pixels.AsSpan(0, midCount * 4).CopyTo(ep.Slice(writeRow * 4, midCount * 4));
                        writeRow += midCount;
                    }

                    int remStart = vBarYOn + vBarShortPixelCount;
                    int botCount = vBarHeight > remStart ? (vBarHeight - remStart) : 0;
                    for (int k = 0; k < botCount; k++)
                    {
                        WriteBgra(ep, writeRow * 4, cb, cg, cr);
                        writeRow++;
                    }

                    _vBarCursor = (_vBarCursor + 1) % VBarCacheSize;
                }

                ref VBarEntry finalEntry = ref _vBarStorage[vBarIndex];
                if (finalEntry.Count != vBarHeight)
                {
                    _undo.TryAdd(vBarIndex, finalEntry);
                    EnsureVBarCapacity(ref finalEntry, vBarHeight);
                    finalEntry.Count = vBarHeight;
                }

                int xDstRel = dstX + xStart;
                int yDstRel = dstY + yStart;

                if (xStart + i < width && xDstRel + i < dstWidth && yStart < height && yDstRel < dstHeight)
                {
                    int count = Math.Min(finalEntry.Count, Math.Min(height - yStart, dstHeight - yDstRel));
                    int colX = xDstRel + i;

                    ReadOnlySpan<byte> srcPixels = finalEntry.Pixels!;
                    for (int y = 0; y < count; y++)
                    {
                        int rowY = yDstRel + y;

                        int dstOff = rowY * dstStride + colX * 4;
                        if (dstOff < 0 || dstOff + 4 > dst.Length)
                            return false;

                        srcPixels.Slice(y * 4, 3).CopyTo(dst[dstOff..]);
                        if (!dstHasAlpha) dst[dstOff + 3] = 255;
                    }
                }
            }
        }

        return true;
    }

    private bool DecompressSubcodecs(
        ReadOnlySpan<byte> subcodecs,
        int width,
        int height,
        Span<byte> dst,
        int dstStride,
        bool dstHasAlpha,
        int dstX,
        int dstY,
        int dstWidth,
        int dstHeight)
    {
        int pos = 0;
        while (pos < subcodecs.Length)
        {
            if (subcodecs.Length - pos < 13)
                return false;

            ushort xStart = BinaryPrimitives.ReadUInt16LittleEndian(subcodecs.Slice(pos, 2));
            ushort yStart = BinaryPrimitives.ReadUInt16LittleEndian(subcodecs.Slice(pos + 2, 2));
            ushort subW = BinaryPrimitives.ReadUInt16LittleEndian(subcodecs.Slice(pos + 4, 2));
            ushort subH = BinaryPrimitives.ReadUInt16LittleEndian(subcodecs.Slice(pos + 6, 2));
            uint bitmapLen = BinaryPrimitives.ReadUInt32LittleEndian(subcodecs.Slice(pos + 8, 4));
            byte subcodecId = subcodecs[pos + 12];
            pos += 13;

            if (bitmapLen > (uint)(subcodecs.Length - pos))
                return false;

            int xDstRel = dstX + xStart;
            int yDstRel = dstY + yStart;
            int visibleW = Math.Min((int)subW, dstWidth - xDstRel);
            int visibleH = Math.Min((int)subH, dstHeight - yDstRel);
            if ((long)xStart + subW > width || (long)yStart + subH > height)
                return false;

            ReadOnlySpan<byte> payload = subcodecs.Slice(pos, (int)bitmapLen);
            pos += (int)bitmapLen;

            switch (subcodecId)
            {
                case 0: // Raw BGR24
                {
                    long expected = (long)subW * subH * 3L;
                    if (payload.Length != expected)
                        return false;
                    if (visibleW > 0 && visibleH > 0)
                    {
                        if (!CheckedRect.TryComputeBufferWindow(xDstRel, yDstRel, visibleW, visibleH, dstStride, dst.Length, out _, out _))
                            return false;

                        int srcStep = subW * 3;
                        for (int y = 0; y < visibleH; y++)
                        {
                            ReadOnlySpan<byte> sRow = payload.Slice(y * srcStep, srcStep);
                            Span<byte> dRow = dst.Slice((yDstRel + y) * dstStride + xDstRel * 4, visibleW * 4);
                            for (int x = 0; x < visibleW; x++)
                            {
                                dRow[x * 4 + 0] = sRow[x * 3 + 0];
                                dRow[x * 4 + 1] = sRow[x * 3 + 1];
                                dRow[x * 4 + 2] = sRow[x * 3 + 2];
                                if (!dstHasAlpha)
                                    dRow[x * 4 + 3] = 0xFF;
                            }
                        }
                    }
                    break;
                }

                case 1: // NSCodec (FREERDP_FLIP_NONE = top-down)
                {
                    if (!_nsc.TryDecompress(
                        payload,
                        subW,
                        subH,
                        dst,
                        dstStride,
                        xDstRel,
                        yDstRel,
                        dstWidth,
                        dstHeight,
                        dstHasAlpha,
                        flipVertical: false))
                    {
                        return false;
                    }
                    break;
                }

                case 2: // RLEX
                {
                    if (!DecompressSubcodecRlex(payload, subW, subH, dst, dstStride, xDstRel, yDstRel, dstWidth, dstHeight, dstHasAlpha))
                        return false;
                    break;
                }

                default:
                    return false;
            }
        }

        return true;
    }

    private static bool DecompressSubcodecRlex(
        ReadOnlySpan<byte> src,
        int width,
        int height,
        Span<byte> dst,
        int dstStride,
        int xDstRel,
        int yDstRel,
        int dstWidth,
        int dstHeight, bool dstHasAlpha)
    {
        if (src.IsEmpty || width <= 0 || height <= 0)
            return false;

        byte paletteCount = src[0];
        if (paletteCount is < 1 or > 127)
            return false;

        int pos = 1;
        if (src.Length - pos < paletteCount * 3)
            return false;

        Span<uint> palette = stackalloc uint[128];
        for (int i = 0; i < paletteCount; i++)
        {
            byte b = src[pos];
            byte g = src[pos + 1];
            byte r = src[pos + 2];
            pos += 3;
            palette[i] = 0xFF000000u | ((uint)r << 16) | ((uint)g << 8) | b;
        }

        long pixelCountLong = (long)width * height;
        if (pixelCountLong > int.MaxValue)
            return false;
        int pixelCount = (int)pixelCountLong;

        int numBits = BitOperations.Log2((uint)(paletteCount - 1)) + 1;
        int stopMask = (1 << numBits) - 1;
        int depthMask = (1 << (8 - numBits)) - 1;

        int pixelIndex = 0;
        int x = 0;
        int y = 0;

        while (pos < src.Length)
        {
            if (src.Length - pos < 2)
                return false;

            byte tmp = src[pos++];
            uint runLengthFactor = src[pos++];

            int suiteDepth = (tmp >> numBits) & depthMask;
            int stopIndex = tmp & stopMask;
            int startIndex = (byte)(stopIndex - suiteDepth);

            if (runLengthFactor >= 0xFF)
            {
                if (src.Length - pos < 2)
                    return false;
                runLengthFactor = BinaryPrimitives.ReadUInt16LittleEndian(src.Slice(pos, 2));
                pos += 2;

                if (runLengthFactor >= 0xFFFF)
                {
                    if (src.Length - pos < 4)
                        return false;
                    runLengthFactor = BinaryPrimitives.ReadUInt32LittleEndian(src.Slice(pos, 4));
                    pos += 4;
                }
            }

            if (startIndex >= paletteCount || stopIndex >= paletteCount || startIndex > 127)
                return false;

            if (runLengthFactor > (uint)(pixelCount - pixelIndex))
                return false;

            uint runColor = palette[startIndex];
            int runCount = (int)runLengthFactor;
            for (int i = 0; i < runCount; i++)
            {
                if (xDstRel + x < dstWidth && yDstRel + y < dstHeight)
                {
                    int off = (yDstRel + y) * dstStride + (xDstRel + x) * 4;
                    if (off < 0 || off + 4 > dst.Length)
                        return false;
                    byte alpha = dst[off + 3];
                    BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(off, 4), runColor);
                    if (dstHasAlpha) dst[off + 3] = alpha;
                }

                if (++x >= width)
                {
                    x = 0;
                    y++;
                }
            }
            pixelIndex += runCount;

            int suitePixels = suiteDepth + 1;
            if (suitePixels > pixelCount - pixelIndex)
                return false;

            int suiteIdx = startIndex;
            for (int i = 0; i < suitePixels; i++)
            {
                if (suiteIdx > 127)
                    return false;

                uint ccolor = palette[suiteIdx++];
                if (xDstRel + x < dstWidth && yDstRel + y < dstHeight)
                {
                    int off = (yDstRel + y) * dstStride + (xDstRel + x) * 4;
                    if (off < 0 || off + 4 > dst.Length)
                        return false;
                    byte alpha = dst[off + 3];
                    BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(off, 4), ccolor);
                    if (dstHasAlpha) dst[off + 3] = alpha;
                }

                if (++x >= width)
                {
                    x = 0;
                    y++;
                }
            }
            pixelIndex += suitePixels;
        }

        return pixelIndex == pixelCount;
    }

    private static void CopyBgraClampedKeepDstAlpha(
        ReadOnlySpan<byte> src,
        int srcStep,
        int width,
        int height,
        Span<byte> dst,
        int dstStride,
        bool dstHasAlpha,
        int dstX,
        int dstY,
        int dstWidth,
        int dstHeight)
    {
        int copyW = width;
        if (dstX + copyW > dstWidth)
            copyW = dstWidth - dstX;

        int copyH = height;
        if (dstY + copyH > dstHeight)
            copyH = dstHeight - dstY;

        if (copyW <= 0 || copyH <= 0)
            return;

        if (!CheckedRect.TryComputeBufferWindow(dstX, dstY, copyW, copyH, dstStride, dst.Length, out _, out _))
            return;

        if (!dstHasAlpha)
        {
            int rowBytes = copyW * 4;
            for (int y = 0; y < copyH; y++)
            {
                ReadOnlySpan<byte> sRow = src.Slice(y * srcStep, rowBytes);
                Span<byte> dRow = dst.Slice((dstY + y) * dstStride + dstX * 4, rowBytes);
                sRow.CopyTo(dRow);
                for (int x = 0; x < copyW; x++)
                    dRow[x * 4 + 3] = 0xFF;
            }
        }
        else
        {
            for (int y = 0; y < copyH; y++)
            {
                ReadOnlySpan<byte> sRow = src.Slice(y * srcStep, copyW * 4);
                Span<byte> dRow = dst.Slice((dstY + y) * dstStride + dstX * 4, copyW * 4);
                for (int x = 0; x < copyW; x++)
                {
                    dRow[x * 4 + 0] = sRow[x * 4 + 0];
                    dRow[x * 4 + 1] = sRow[x * 4 + 1];
                    dRow[x * 4 + 2] = sRow[x * 4 + 2];
                }
            }
        }
    }

    private static void EnsureVBarCapacity(ref VBarEntry entry, int pixelCount)
    {
        int needed = Math.Max(4, pixelCount * 4);
        if (entry.Pixels is null)
        {
            entry.Pixels = new byte[needed];
        }
        else if (entry.Pixels.Length < needed)
        {
            int oldLen = entry.Pixels.Length;
            Array.Resize(ref entry.Pixels, needed);
            entry.Pixels.AsSpan(oldLen).Clear();
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WriteBgra(Span<byte> dst, int offset, byte b, byte g, byte r)
    {
        dst[offset + 0] = b;
        dst[offset + 1] = g;
        dst[offset + 2] = r;
        dst[offset + 3] = 0xFF;
    }
}

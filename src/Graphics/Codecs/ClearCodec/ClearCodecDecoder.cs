using System.Buffers.Binary;
using System.Runtime.CompilerServices;

namespace HvRDP.Codecs;

/// <summary>
/// ClearCodec 3-layer stateful decoder with 32,768-slot V-Bar cache,
/// 16,384-slot Short V-Bar cache, 4,000-slot Glyph cache, and Raw / NSCodec / RLEX residual subcodecs.
/// </summary>
internal sealed partial class ClearCodecDecoder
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

    private readonly GlyphEntry[] _glyphCache = new GlyphEntry[GlyphCacheSize];
    private readonly VBarEntry[] _vBarStorage = new VBarEntry[VBarCacheSize];
    private readonly VBarEntry[] _shortVBarStorage = new VBarEntry[ShortVBarCacheSize];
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
    private int _vBarCursor;
    private int _shortVBarCursor;

    public void Reset()
    {
        _started = false;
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
        if (_started && sequence != _seqNumber) return false;

        var old = (_vBarCursor, _shortVBarCursor);
        bool committed = false;
        try
        {
            if (!DecodePacket(src, width, height, dst, dstStride, dstHasAlpha, dstX, dstY, dstWidth, dstHeight))
                return false;
            _seqNumber = (uint)((sequence + 1) & 255);
            _started = committed = true;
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
                (_vBarCursor, _shortVBarCursor) = old;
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

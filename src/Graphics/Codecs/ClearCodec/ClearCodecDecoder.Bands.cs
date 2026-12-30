using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace HvRDP.Codecs;

internal sealed partial class ClearCodecDecoder
{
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
                    BgraRows.ExpandBgr24(bands.Slice(pos, vBarShortPixelCount * 3), sp[..(vBarShortPixelCount * 4)], false);
                    pos += vBarShortPixelCount * 3;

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
                        BgraRows.Fill(hitEntry.Pixels.AsSpan(0, vBarHeight * 4), 0, false);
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
                    uint background = (uint)(cb | cg << 8 | cr << 16);
                    int writeRow = Math.Min(vBarYOn, vBarHeight);
                    BgraRows.Fill(ep[..(writeRow * 4)], background, false);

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
                    BgraRows.Fill(ep.Slice(writeRow * 4, botCount * 4), background, false);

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

                    if (!CheckedRect.TryComputeBufferWindow(colX, yDstRel, 1, count, dstStride, dst.Length, out _, out _))
                        return false;

                    ReadOnlySpan<uint> colors = MemoryMarshal.Cast<byte, uint>(finalEntry.Pixels.AsSpan(0, count * 4));
                    ref byte start = ref dst[yDstRel * dstStride + colX * 4];
                    for (int y = 0; y < colors.Length; y++)
                    {
                        ref byte pixel = ref Unsafe.Add(ref start, y * dstStride);
                        uint color = colors[y];
                        if (dstHasAlpha)
                            color = (color & 0x00FFFFFF) | (Unsafe.ReadUnaligned<uint>(ref pixel) & 0xFF000000);
                        Unsafe.WriteUnaligned(ref pixel, color);
                    }
                }
            }
        }

        return true;
    }
}

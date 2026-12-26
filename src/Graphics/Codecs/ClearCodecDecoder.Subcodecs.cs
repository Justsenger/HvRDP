using System.Buffers.Binary;
using System.Numerics;

namespace HvRDP.Codecs;

internal sealed partial class ClearCodecDecoder
{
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

                case 1: // NSCodec (top-down)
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
}

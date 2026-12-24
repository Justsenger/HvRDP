using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace HvRDP.Codecs;

/// <summary>
/// Pure C# SIMD RDP 6.0 Planar Bitmap decoder (<c>MS-RDPEGDI §2.2.2.5.1</c>) with 100% SHA-256
/// zero-byte-error parity against FreeRDP <c>planar.c</c> and <c>prim_YCoCg.c</c>.
/// </summary>
internal sealed class PlanarDecoder
{
    private const byte FormatHeaderCllMask = 0x07;
    private const byte FormatHeaderCs = 0x08;
    private const byte FormatHeaderRle = 0x10;
    private const byte FormatHeaderNa = 0x20;

    private byte[] _tempBgra = [];
    private byte[] _rlePlanes = [];
    private byte[] _deltaPlanes = [];

    public bool TryDecompress(
        ReadOnlySpan<byte> src,
        int srcWidth,
        int srcHeight,
        Span<byte> dst,
        int dstStride,
        int dstX,
        int dstY,
        int dstWidth,
        int dstHeight,
        bool dstHasAlpha,
        bool flipVertical)
    {
        if (src.IsEmpty || dst.IsEmpty)
            return false;
        if (srcWidth <= 0 || srcHeight <= 0 || srcWidth > HvRdpLimits.MaxSurfaceDimension || srcHeight > HvRdpLimits.MaxSurfaceDimension)
            return false;
        if (dstWidth <= 0 || dstHeight <= 0 || dstX < 0 || dstY < 0 || dstX >= dstWidth || dstY >= dstHeight)
            return false;

        int w = Math.Min(srcWidth, dstWidth - dstX);
        int h = Math.Min(srcHeight, dstHeight - dstY);
        if (w <= 0 || h <= 0)
            return true;

        if (!CheckedRect.TryComputeBufferWindow(dstX, dstY, w, h, dstStride, dst.Length, out _, out _))
            return false;

        long pixelsLong = (long)srcWidth * srcHeight;
        if (pixelsLong <= 0 || pixelsLong > HvRdpLimits.MaxFrameBufferBytes / 4)
            return false;
        int planeSize = (int)pixelsLong;

        byte formatHeader = src[0];
        int cll = formatHeader & FormatHeaderCllMask;
        bool cs = (formatHeader & FormatHeaderCs) != 0;
        bool rle = (formatHeader & FormatHeaderRle) != 0;
        bool alpha = (formatHeader & FormatHeaderNa) == 0;
        bool useAlpha = alpha && dstHasAlpha;

        if (cll == 0 && cs)
            return false;

        int subWidth = (srcWidth / 2) + (srcWidth % 2);
        int subHeight = (srcHeight / 2) + (srcHeight % 2);
        int subSize = subWidth * subHeight;

        Span<int> rawSizes = stackalloc int[4];
        Span<int> rawWidths = stackalloc int[4];
        Span<int> rawHeights = stackalloc int[4];

        rawSizes[0] = planeSize;
        rawWidths[0] = srcWidth;
        rawHeights[0] = srcHeight;

        rawSizes[1] = cs ? subSize : planeSize;
        rawWidths[1] = cs ? subWidth : srcWidth;
        rawHeights[1] = cs ? subHeight : srcHeight;

        rawSizes[2] = cs ? subSize : planeSize;
        rawWidths[2] = cs ? subWidth : srcWidth;
        rawHeights[2] = cs ? subHeight : srcHeight;

        rawSizes[3] = planeSize;
        rawWidths[3] = srcWidth;
        rawHeights[3] = srcHeight;

        ReadOnlySpan<byte> body = src[1..];
        Span<int> planeOffsets = stackalloc int[4];
        Span<int> rleSizes = stackalloc int[4];

        if (!rle)
        {
            long baseBytes = cs ? (planeSize + (planeSize / 2)) : ((long)planeSize * 3L);
            long requiredMin = alpha ? (planeSize + baseBytes) : baseBytes;
            if (body.Length < requiredMin)
                return false;

            if (alpha)
            {
                planeOffsets[3] = 0;
                planeOffsets[0] = planeOffsets[3] + rawSizes[3];
                planeOffsets[1] = planeOffsets[0] + rawSizes[0];
                planeOffsets[2] = planeOffsets[1] + rawSizes[1];
            }
            else
            {
                planeOffsets[3] = -1;
                planeOffsets[0] = 0;
                planeOffsets[1] = planeOffsets[0] + rawSizes[0];
                planeOffsets[2] = planeOffsets[1] + rawSizes[1];
            }

            if (planeOffsets[2] + rawSizes[2] > body.Length)
                return false;
        }
        else
        {
            int cursor = 0;
            if (alpha)
            {
                planeOffsets[3] = cursor;
                int sz3 = SkipPlaneRle(body[cursor..], rawWidths[3], rawHeights[3]);
                if (sz3 < 0)
                    return false;
                rleSizes[3] = sz3;
                cursor += sz3;
            }
            else
            {
                planeOffsets[3] = -1;
            }

            planeOffsets[0] = cursor;
            int sz0 = SkipPlaneRle(body[cursor..], rawWidths[0], rawHeights[0]);
            if (sz0 < 0)
                return false;
            rleSizes[0] = sz0;
            cursor += sz0;

            planeOffsets[1] = cursor;
            int sz1 = SkipPlaneRle(body[cursor..], rawWidths[1], rawHeights[1]);
            if (sz1 < 1)
                return false;
            rleSizes[1] = sz1;
            cursor += sz1;

            planeOffsets[2] = cursor;
            int sz2 = SkipPlaneRle(body[cursor..], rawWidths[2], rawHeights[2]);
            if (sz2 < 1)
                return false;
            rleSizes[2] = sz2;
        }

        EnsureCapacity(ref _tempBgra, planeSize * 4);
        Span<byte> temp = _tempBgra.AsSpan(0, planeSize * 4);
        int tempStep = srcWidth * 4;

        if (cll == 0)
        {
            // RGB mode (no chroma subsampling allowed when cll == 0).
            if (!rle)
            {
                ReadOnlySpan<byte> pR = body.Slice(planeOffsets[0], rawSizes[0]);
                ReadOnlySpan<byte> pG = body.Slice(planeOffsets[1], rawSizes[1]);
                ReadOnlySpan<byte> pB = body.Slice(planeOffsets[2], rawSizes[2]);
                ReadOnlySpan<byte> pA = useAlpha ? body.Slice(planeOffsets[3], rawSizes[3]) : ReadOnlySpan<byte>.Empty;

                DecompressPlanesRaw(pR, pG, pB, pA, useAlpha, temp, tempStep, srcWidth, srcHeight, flipVertical);
            }
            else
            {
                if (!DecompressPlaneRleInterleaved(body.Slice(planeOffsets[0], rleSizes[0]), temp, tempStep, srcWidth, srcHeight, channel: 2, flipVertical))
                    return false;
                if (!DecompressPlaneRleInterleaved(body.Slice(planeOffsets[1], rleSizes[1]), temp, tempStep, srcWidth, srcHeight, channel: 1, flipVertical))
                    return false;
                if (!DecompressPlaneRleInterleaved(body.Slice(planeOffsets[2], rleSizes[2]), temp, tempStep, srcWidth, srcHeight, channel: 0, flipVertical))
                    return false;

                if (useAlpha)
                {
                    if (!DecompressPlaneRleInterleaved(body.Slice(planeOffsets[3], rleSizes[3]), temp, tempStep, srcWidth, srcHeight, channel: 3, flipVertical))
                        return false;
                }
                else
                {
                    SetPlaneConstant(temp, tempStep, srcWidth, srcHeight, channel: 3, value: 0xFF);
                }
            }

            CopySubRectTopDown(temp, tempStep, dst, dstStride, dstX, dstY, w, h);
            return true;
        }

        // YCoCg mode (cll in 1..7)
        ReadOnlySpan<byte> planeY;
        ReadOnlySpan<byte> planeCo;
        ReadOnlySpan<byte> planeCg;
        ReadOnlySpan<byte> planeA;

        if (rle)
        {
            EnsureCapacity(ref _rlePlanes, planeSize * 4);
            Span<byte> rleBufA = _rlePlanes.AsSpan(0, planeSize);
            Span<byte> rleBufY = _rlePlanes.AsSpan(planeSize, planeSize);
            Span<byte> rleBufCo = _rlePlanes.AsSpan(planeSize * 2, planeSize);
            Span<byte> rleBufCg = _rlePlanes.AsSpan(planeSize * 3, planeSize);

            if (useAlpha)
            {
                if (!DecompressPlaneRleOnly(body.Slice(planeOffsets[3], rleSizes[3]), rleBufA[..rawSizes[3]], rawWidths[3], rawHeights[3]))
                    return false;
            }

            if (!DecompressPlaneRleOnly(body.Slice(planeOffsets[0], rleSizes[0]), rleBufY[..rawSizes[0]], rawWidths[0], rawHeights[0]))
                return false;
            if (!DecompressPlaneRleOnly(body.Slice(planeOffsets[1], rleSizes[1]), rleBufCo[..rawSizes[1]], rawWidths[1], rawHeights[1]))
                return false;
            if (!DecompressPlaneRleOnly(body.Slice(planeOffsets[2], rleSizes[2]), rleBufCg[..rawSizes[2]], rawWidths[2], rawHeights[2]))
                return false;

            planeY = rleBufY[..rawSizes[0]];
            planeCo = rleBufCo[..rawSizes[1]];
            planeCg = rleBufCg[..rawSizes[2]];
            planeA = useAlpha ? rleBufA[..rawSizes[3]] : ReadOnlySpan<byte>.Empty;
        }
        else
        {
            planeY = body.Slice(planeOffsets[0], rawSizes[0]);
            planeCo = body.Slice(planeOffsets[1], rawSizes[1]);
            planeCg = body.Slice(planeOffsets[2], rawSizes[2]);
            planeA = useAlpha ? body.Slice(planeOffsets[3], rawSizes[3]) : ReadOnlySpan<byte>.Empty;
        }

        if (cs)
        {
            EnsureCapacity(ref _deltaPlanes, planeSize * 2);
            Span<byte> expCo = _deltaPlanes.AsSpan(0, planeSize);
            Span<byte> expCg = _deltaPlanes.AsSpan(planeSize, planeSize);

            if (!SubsampleExpand(planeCo, srcWidth, srcHeight, rawWidths[1], rawHeights[1], expCo))
                return false;
            if (!SubsampleExpand(planeCg, srcWidth, srcHeight, rawWidths[2], rawHeights[2], expCg))
                return false;

            planeCo = expCo;
            planeCg = expCg;
        }

        // Pack [Cg, Co, Y, A] into temp matching planar_decompress_planes_raw
        DecompressPlanesRaw(planeY, planeCo, planeCg, planeA, useAlpha, temp, tempStep, srcWidth, srcHeight, flipVertical);
        ConvertYCoCgToBgra(temp, tempStep, dst, dstStride, dstX, dstY, w, h, cll, alpha, useAlpha);
        return true;
    }

    private static int SkipPlaneRle(ReadOnlySpan<byte> src, int width, int height)
    {
        int used = 0;
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width;)
            {
                if (used >= src.Length)
                    return -1;

                byte ctrl = src[used++];
                int nRunLength = ctrl & 0x0F;
                int cRawBytes = (ctrl >> 4) & 0x0F;

                if (nRunLength == 1)
                {
                    nRunLength = cRawBytes + 16;
                    cRawBytes = 0;
                }
                else if (nRunLength == 2)
                {
                    nRunLength = cRawBytes + 32;
                    cRawBytes = 0;
                }

                used += cRawBytes;
                x += cRawBytes + nRunLength;
                if (x > width || used > src.Length)
                    return -1;
            }
        }

        return used;
    }

    private static bool DecompressPlaneRleOnly(ReadOnlySpan<byte> src, Span<byte> dst, int width, int height)
    {
        if (dst.Length < width * height)
            return false;

        int srcPos = 0;
        for (int y = 0; y < height; y++)
        {
            int rowStart = y * width;
            int prevRowStart = (y - 1) * width;
            short pixel = 0;

            for (int x = 0; x < width;)
            {
                if (srcPos >= src.Length)
                    return false;

                byte ctrl = src[srcPos++];
                int nRunLength = ctrl & 0x0F;
                int cRawBytes = (ctrl >> 4) & 0x0F;

                if (nRunLength == 1)
                {
                    nRunLength = cRawBytes + 16;
                    cRawBytes = 0;
                }
                else if (nRunLength == 2)
                {
                    nRunLength = cRawBytes + 32;
                    cRawBytes = 0;
                }

                if (x + cRawBytes + nRunLength > width || src.Length - srcPos < cRawBytes)
                    return false;

                if (y == 0)
                {
                    while (cRawBytes-- > 0)
                    {
                        pixel = src[srcPos++];
                        dst[rowStart + x++] = (byte)pixel;
                    }
                    while (nRunLength-- > 0)
                    {
                        dst[rowStart + x++] = (byte)pixel;
                    }
                }
                else
                {
                    while (cRawBytes-- > 0)
                    {
                        byte d = src[srcPos++];
                        pixel = (d & 1) != 0 ? (short)(-((d >> 1) + 1)) : (short)(d >> 1);
                        dst[rowStart + x] = (byte)(dst[prevRowStart + x] + pixel);
                        x++;
                    }
                    while (nRunLength-- > 0)
                    {
                        dst[rowStart + x] = (byte)(dst[prevRowStart + x] + pixel);
                        x++;
                    }
                }
            }
        }

        return true;
    }

    private static bool DecompressPlaneRleInterleaved(
        ReadOnlySpan<byte> src,
        Span<byte> dst,
        int dstStep,
        int width,
        int height,
        int channel,
        bool flipVertical)
    {
        int beg = flipVertical ? (height - 1) : 0;
        int end = flipVertical ? -1 : height;
        int inc = flipVertical ? -1 : 1;

        int srcPos = 0;
        int prevRowOffset = -1;

        for (int y = beg; y != end; y += inc)
        {
            int rowOffset = y * dstStep + channel;
            short pixel = 0;

            for (int x = 0; x < width;)
            {
                if (srcPos >= src.Length)
                    return false;

                byte ctrl = src[srcPos++];
                int nRunLength = ctrl & 0x0F;
                int cRawBytes = (ctrl >> 4) & 0x0F;

                if (nRunLength == 1)
                {
                    nRunLength = cRawBytes + 16;
                    cRawBytes = 0;
                }
                else if (nRunLength == 2)
                {
                    nRunLength = cRawBytes + 32;
                    cRawBytes = 0;
                }

                if (x + cRawBytes + nRunLength > width || src.Length - srcPos < cRawBytes)
                    return false;

                if (prevRowOffset < 0)
                {
                    while (cRawBytes-- > 0)
                    {
                        pixel = src[srcPos++];
                        dst[rowOffset + x * 4] = (byte)pixel;
                        x++;
                    }
                    while (nRunLength-- > 0)
                    {
                        dst[rowOffset + x * 4] = (byte)pixel;
                        x++;
                    }
                }
                else
                {
                    while (cRawBytes-- > 0)
                    {
                        byte d = src[srcPos++];
                        pixel = (d & 1) != 0 ? (short)(-((d >> 1) + 1)) : (short)(d >> 1);
                        dst[rowOffset + x * 4] = (byte)(dst[prevRowOffset + x * 4] + pixel);
                        x++;
                    }
                    while (nRunLength-- > 0)
                    {
                        dst[rowOffset + x * 4] = (byte)(dst[prevRowOffset + x * 4] + pixel);
                        x++;
                    }
                }
            }

            prevRowOffset = rowOffset;
        }

        return true;
    }

    private static void SetPlaneConstant(Span<byte> dst, int dstStep, int width, int height, int channel, byte value)
    {
        for (int y = 0; y < height; y++)
        {
            int row = y * dstStep + channel;
            for (int x = 0; x < width; x++)
                dst[row + x * 4] = value;
        }
    }

    private static void DecompressPlanesRaw(
        ReadOnlySpan<byte> pR,
        ReadOnlySpan<byte> pG,
        ReadOnlySpan<byte> pB,
        ReadOnlySpan<byte> pA,
        bool useAlpha,
        Span<byte> dst,
        int dstStep,
        int width,
        int height,
        bool flipVertical)
    {
        int beg = flipVertical ? (height - 1) : 0;
        int end = flipVertical ? -1 : height;
        int inc = flipVertical ? -1 : 1;
        int srcIdx = 0;

        for (int y = beg; y != end; y += inc)
        {
            Span<byte> row = dst.Slice(y * dstStep, width * 4);
            if (useAlpha)
            {
                for (int x = 0; x < width; x++)
                {
                    row[x * 4 + 0] = pB[srcIdx];
                    row[x * 4 + 1] = pG[srcIdx];
                    row[x * 4 + 2] = pR[srcIdx];
                    row[x * 4 + 3] = pA[srcIdx];
                    srcIdx++;
                }
            }
            else
            {
                for (int x = 0; x < width; x++)
                {
                    row[x * 4 + 0] = pB[srcIdx];
                    row[x * 4 + 1] = pG[srcIdx];
                    row[x * 4 + 2] = pR[srcIdx];
                    row[x * 4 + 3] = 0xFF;
                    srcIdx++;
                }
            }
        }
    }

    private static bool SubsampleExpand(
        ReadOnlySpan<byte> plane,
        int width,
        int height,
        int planeWidth,
        int planeHeight,
        Span<byte> expanded)
    {
        if (width > planeWidth * 2 || height > planeHeight * 2)
            return false;
        if (plane.Length < planeWidth * planeHeight || expanded.Length < width * height)
            return false;

        int pos = 0;
        for (int y = 0; y < height; y++)
        {
            ReadOnlySpan<byte> srcRow = plane.Slice((y / 2) * planeWidth, planeWidth);
            for (int x = 0; x < width; x++)
                expanded[pos++] = srcRow[x / 2];
        }

        return true;
    }

    private static void ConvertYCoCgToBgra(
        ReadOnlySpan<byte> srcTemp,
        int srcStep,
        Span<byte> dst,
        int dstStride,
        int dstX,
        int dstY,
        int width,
        int height,
        int cll,
        bool wireAlpha, bool withAlpha)
    {
        int cllShift = cll - 1;
        int simdLeftShift = 8 + cllShift;
        Vector128<short> zero = Vector128<short>.Zero;
        Vector128<short> max255 = Vector128.Create((short)255);

        Span<ushort> cgBuf = stackalloc ushort[8];
        Span<ushort> coBuf = stackalloc ushort[8];
        Span<short> yBuf = stackalloc short[8];
        Span<short> rOut = stackalloc short[8];
        Span<short> gOut = stackalloc short[8];
        Span<short> bOut = stackalloc short[8];

        for (int y = 0; y < height; y++)
        {
            ReadOnlySpan<byte> sRow = srcTemp.Slice(y * srcStep, width * 4);
            Span<byte> dRow = dst.Slice((dstY + y) * dstStride + dstX * 4, width * 4);

            int x = 0;
            if (Vector128.IsHardwareAccelerated)
            {
                for (; x <= width - 8; x += 8)
                {
                    for (int k = 0; k < 8; k++)
                    {
                        int off = (x + k) * 4;
                        cgBuf[k] = sRow[off + 0];
                        coBuf[k] = sRow[off + 1];
                        yBuf[k] = sRow[off + 2];
                    }

                    Vector128<short> vCg = Vector128.ShiftRightArithmetic(
                        Vector128.ShiftLeft(Vector128.Create((ReadOnlySpan<ushort>)cgBuf).AsInt16(), simdLeftShift),
                        8);
                    Vector128<short> vCo = Vector128.ShiftRightArithmetic(
                        Vector128.ShiftLeft(Vector128.Create((ReadOnlySpan<ushort>)coBuf).AsInt16(), simdLeftShift),
                        8);
                    Vector128<short> vY = Vector128.Create((ReadOnlySpan<short>)yBuf);

                    // AYCoCg carries R-B. The destination may discard alpha independently.
                    if (wireAlpha) vCo = -vCo;
                    Vector128<short> vT = vY - vCg;
                    Vector128<short> vB = Vector128.Min(Vector128.Max(vT + vCo, zero), max255);
                    Vector128<short> vG = Vector128.Min(Vector128.Max(vY + vCg, zero), max255);
                    Vector128<short> vR = Vector128.Min(Vector128.Max(vT - vCo, zero), max255);

                    vB.CopyTo(bOut);
                    vG.CopyTo(gOut);
                    vR.CopyTo(rOut);

                    for (int k = 0; k < 8; k++)
                    {
                        int off = (x + k) * 4;
                        dRow[off + 0] = (byte)bOut[k];
                        dRow[off + 1] = (byte)gOut[k];
                        dRow[off + 2] = (byte)rOut[k];
                        dRow[off + 3] = withAlpha ? sRow[off + 3] : (byte)0xFF;
                    }
                }
            }

            for (; x < width; x++)
            {
                int off = x * 4;
                short cg = (short)(sbyte)(sRow[off + 0] << cllShift);
                short co = (short)(sbyte)(sRow[off + 1] << cllShift);
                short yVal = sRow[off + 2];
                if (wireAlpha) co = (short)-co;
                short t = (short)(yVal - cg);

                dRow[off + 0] = ClampByte(t + co);
                dRow[off + 1] = ClampByte(yVal + cg);
                dRow[off + 2] = ClampByte(t - co);
                dRow[off + 3] = withAlpha ? sRow[off + 3] : (byte)0xFF;
            }
        }
    }

    private static void CopySubRectTopDown(
        ReadOnlySpan<byte> src,
        int srcStep,
        Span<byte> dst,
        int dstStride,
        int dstX,
        int dstY,
        int width,
        int height)
    {
        int rowBytes = width * 4;
        for (int y = 0; y < height; y++)
            src.Slice(y * srcStep, rowBytes).CopyTo(dst.Slice((dstY + y) * dstStride + dstX * 4, rowBytes));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static byte ClampByte(int val) =>
        val < 0 ? (byte)0 : (val > 255 ? (byte)255 : (byte)val);

    private static void EnsureCapacity(ref byte[] buffer, int needed)
    {
        if (buffer.Length < needed)
            buffer = new byte[needed];
    }
}

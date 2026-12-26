namespace HvRDP.Codecs;

internal sealed partial class PlanarDecoder
{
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
}

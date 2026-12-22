using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace HvRDP.Codecs;

/// <summary>
/// Pure C# SIMD NSCodec decoder (<c>MS-RDPNSC</c>) with 4-plane RLE and <see cref="Vector128{T}"/>
/// CoCg-R → BGRA32 color conversion matching FreeRDP <c>nsc.c</c> and <c>nsc_sse2.c</c> byte-for-byte.
/// </summary>
internal sealed class NsCodecDecoder
{
    private byte[] _planeBuffer = [];

    public bool TryDecompress(
        ReadOnlySpan<byte> src,
        int width,
        int height,
        Span<byte> dst,
        int dstStride,
        int dstX,
        int dstY,
        int dstWidth,
        int dstHeight,
        bool dstHasAlpha,
        bool flipVertical)
    {
        // MS-RDPNSC header: PlaneByteCount[4] (16) + ColorLossLevel (1) + ChromaSubsamplingLevel (1) + Reserved (2) = 20 bytes
        if (src.Length < 20 || dst.IsEmpty)
            return false;
        if (width <= 0 || height <= 0 || width > HvRdpLimits.MaxSurfaceDimension || height > HvRdpLimits.MaxSurfaceDimension)
            return false;
        if (dstWidth <= 0 || dstHeight <= 0 || dstX < 0 || dstY < 0 || dstX >= dstWidth || dstY >= dstHeight)
            return false;

        Span<uint> planeByteCount = stackalloc uint[4];
        ulong totalCompressed = 0;
        for (int i = 0; i < 4; i++)
        {
            planeByteCount[i] = BinaryPrimitives.ReadUInt32LittleEndian(src.Slice(i * 4, 4));
            totalCompressed += planeByteCount[i];
        }

        byte colorLossLevel = src[16];
        if (colorLossLevel is < 1 or > 7)
            return false;

        byte chromaSubsamplingLevel = src[17];
        if ((ulong)(src.Length - 20) < totalCompressed)
            return false;

        int tempWidth = (width + 7) & ~7;
        int tempHeight = (height + 1) & ~1;
        long maxPlaneBytesLong = (long)tempWidth * tempHeight;
        if (maxPlaneBytesLong <= 0 || maxPlaneBytesLong > HvRdpLimits.MaxFrameBufferBytes / 4)
            return false;

        int maxPlaneBytes = (int)maxPlaneBytesLong;
        Span<int> orgByteCount = stackalloc int[4];
        if (chromaSubsamplingLevel != 0)
        {
            orgByteCount[0] = tempWidth * height;
            orgByteCount[1] = (tempWidth >> 1) * (tempHeight >> 1);
            orgByteCount[2] = (tempWidth >> 1) * (tempHeight >> 1);
            orgByteCount[3] = width * height;
        }
        else
        {
            int px = width * height;
            orgByteCount[0] = px;
            orgByteCount[1] = px;
            orgByteCount[2] = px;
            orgByteCount[3] = px;
        }

        for (int i = 0; i < 4; i++)
        {
            if (planeByteCount[i] > (uint)orgByteCount[i])
                return false;
        }

        int totalPlaneAlloc = maxPlaneBytes * 4;
        if (_planeBuffer.Length < totalPlaneAlloc)
            _planeBuffer = new byte[totalPlaneAlloc];

        int cursor = 20;
        for (int i = 0; i < 4; i++)
        {
            int pLen = (int)planeByteCount[i];
            int origLen = orgByteCount[i];
            Span<byte> outPlane = _planeBuffer.AsSpan(i * maxPlaneBytes, origLen);

            if (pLen == 0)
            {
                outPlane.Fill(0xFF);
            }
            else if (pLen < origLen)
            {
                if (!TryRleDecode(src.Slice(cursor, pLen), outPlane))
                    return false;
            }
            else
            {
                src.Slice(cursor, origLen).CopyTo(outPlane);
            }

            cursor += pLen;
        }

        int copyW = Math.Min(width, dstWidth - dstX);
        int copyH = Math.Min(height, dstHeight - dstY);
        if (copyW <= 0 || copyH <= 0)
            return true;

        if (!CheckedRect.TryComputeBufferWindow(dstX, dstY, copyW, copyH, dstStride, dst.Length, out _, out _))
            return false;

        ReadOnlySpan<byte> yPlane = _planeBuffer.AsSpan(0, orgByteCount[0]);
        ReadOnlySpan<byte> coPlane = _planeBuffer.AsSpan(maxPlaneBytes, orgByteCount[1]);
        ReadOnlySpan<byte> cgPlane = _planeBuffer.AsSpan(maxPlaneBytes * 2, orgByteCount[2]);
        ReadOnlySpan<byte> aPlane = _planeBuffer.AsSpan(maxPlaneBytes * 3, orgByteCount[3]);

        ConvertCoCgRToBgra(
            yPlane,
            coPlane,
            cgPlane,
            aPlane,
            width,
            height,
            tempWidth,
            colorLossLevel,
            chromaSubsamplingLevel != 0,
            dst,
            dstStride,
            dstX,
            dstY,
            copyW,
            copyH,
            dstHasAlpha,
            flipVertical);

        return true;
    }

    private static bool TryRleDecode(ReadOnlySpan<byte> input, Span<byte> output)
    {
        int inPos = 0;
        int outPos = 0;
        int left = output.Length;

        while (left > 4)
        {
            if (inPos >= input.Length)
                return false;

            byte value = input[inPos++];
            if (left == 5)
            {
                output[outPos++] = value;
                left--;
            }
            else
            {
                if (inPos >= input.Length)
                    return false;

                if (value == input[inPos])
                {
                    inPos++;
                    if (inPos >= input.Length)
                        return false;

                    uint runLen;
                    if (input[inPos] < 0xFF)
                    {
                        runLen = (uint)input[inPos++] + 2u;
                    }
                    else
                    {
                        if (input.Length - inPos < 5)
                            return false;
                        inPos++;
                        runLen = BinaryPrimitives.ReadUInt32LittleEndian(input.Slice(inPos, 4));
                        inPos += 4;
                    }

                    if (runLen == 0 || runLen > (uint)left)
                        return false;

                    int count = (int)runLen;
                    output.Slice(outPos, count).Fill(value);
                    outPos += count;
                    left -= count;
                }
                else
                {
                    output[outPos++] = value;
                    left--;
                }
            }
        }

        if (left < 4 || input.Length - inPos < 4)
            return false;

        input.Slice(inPos, 4).CopyTo(output.Slice(outPos, 4));
        return true;
    }

    private static void ConvertCoCgRToBgra(
        ReadOnlySpan<byte> yPlane,
        ReadOnlySpan<byte> coPlane,
        ReadOnlySpan<byte> cgPlane,
        ReadOnlySpan<byte> aPlane,
        int width,
        int height,
        int tempWidth,
        byte colorLossLevel,
        bool subsampled,
        Span<byte> dst,
        int dstStride,
        int dstX,
        int dstY,
        int copyW,
        int copyH,
        bool dstHasAlpha,
        bool flipVertical)
    {
        int shift = colorLossLevel - 1;
        int simdLeftShift = 8 + shift;
        int yStride = subsampled ? tempWidth : width;
        int cStride = subsampled ? (tempWidth >> 1) : width;

        Vector128<short> zero = Vector128<short>.Zero;
        Vector128<short> max255 = Vector128.Create((short)255);

        Span<short> yBuf = stackalloc short[8];
        Span<ushort> coBuf = stackalloc ushort[8];
        Span<ushort> cgBuf = stackalloc ushort[8];
        Span<short> rOut = stackalloc short[8];
        Span<short> gOut = stackalloc short[8];
        Span<short> bOut = stackalloc short[8];

        for (int row = 0; row < copyH; row++)
        {
            int srcY = flipVertical ? (height - 1 - row) : row;
            ReadOnlySpan<byte> yRow = yPlane.Slice(srcY * yStride, width);
            ReadOnlySpan<byte> coRow = coPlane.Slice((subsampled ? (srcY >> 1) : srcY) * cStride, cStride);
            ReadOnlySpan<byte> cgRow = cgPlane.Slice((subsampled ? (srcY >> 1) : srcY) * cStride, cStride);
            ReadOnlySpan<byte> aRow = aPlane.Slice(srcY * width, width);
            Span<byte> dRow = dst.Slice((dstY + row) * dstStride + dstX * 4, copyW * 4);

            int x = 0;
            if (Vector128.IsHardwareAccelerated)
            {
                for (; x <= copyW - 8; x += 8)
                {
                    if (subsampled)
                    {
                        for (int k = 0; k < 8; k++)
                        {
                            int sx = x + k;
                            yBuf[k] = yRow[sx];
                            coBuf[k] = coRow[sx >> 1];
                            cgBuf[k] = cgRow[sx >> 1];
                        }
                    }
                    else
                    {
                        for (int k = 0; k < 8; k++)
                        {
                            int sx = x + k;
                            yBuf[k] = yRow[sx];
                            coBuf[k] = coRow[sx];
                            cgBuf[k] = cgRow[sx];
                        }
                    }

                    Vector128<short> vY = Vector128.Create((ReadOnlySpan<short>)yBuf);
                    Vector128<short> vCo = Vector128.ShiftRightArithmetic(
                        Vector128.ShiftLeft(Vector128.Create((ReadOnlySpan<ushort>)coBuf).AsInt16(), simdLeftShift),
                        8);
                    Vector128<short> vCg = Vector128.ShiftRightArithmetic(
                        Vector128.ShiftLeft(Vector128.Create((ReadOnlySpan<ushort>)cgBuf).AsInt16(), simdLeftShift),
                        8);

                    Vector128<short> vYmCg = vY - vCg;
                    Vector128<short> vR = Vector128.Min(Vector128.Max(vYmCg + vCo, zero), max255);
                    Vector128<short> vG = Vector128.Min(Vector128.Max(vY + vCg, zero), max255);
                    Vector128<short> vB = Vector128.Min(Vector128.Max(vYmCg - vCo, zero), max255);

                    vB.CopyTo(bOut);
                    vG.CopyTo(gOut);
                    vR.CopyTo(rOut);

                    for (int k = 0; k < 8; k++)
                    {
                        int off = (x + k) * 4;
                        dRow[off + 0] = (byte)bOut[k];
                        dRow[off + 1] = (byte)gOut[k];
                        dRow[off + 2] = (byte)rOut[k];
                        dRow[off + 3] = dstHasAlpha ? aRow[x + k] : (byte)0xFF;
                    }
                }
            }

            for (; x < copyW; x++)
            {
                short yVal = yRow[x];
                int cx = subsampled ? (x >> 1) : x;
                short co = (short)(sbyte)(coRow[cx] << shift);
                short cg = (short)(sbyte)(cgRow[cx] << shift);

                int off = x * 4;
                dRow[off + 0] = ClampByte(yVal - co - cg);
                dRow[off + 1] = ClampByte(yVal + cg);
                dRow[off + 2] = ClampByte(yVal + co - cg);
                dRow[off + 3] = dstHasAlpha ? aRow[x] : (byte)0xFF;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static byte ClampByte(int val) =>
        val < 0 ? (byte)0 : (val > 255 ? (byte)255 : (byte)val);
}

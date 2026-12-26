using System.Buffers.Binary;
using System.Runtime.CompilerServices;

namespace HvRDP.Codecs;

internal sealed partial class RleBitmapDecoder
{
    private static bool DecompressCore(
        ReadOnlySpan<byte> src,
        Span<byte> dst,
        int rowDelta,
        int pixelSize,
        uint whitePixel)
    {
        int srcPos = 0;
        int dstPos = 0;
        uint fgPel = whitePixel;
        bool insertFgPel = false;
        bool firstLine = true;

        while (srcPos < src.Length)
        {
            if (firstLine && dstPos >= rowDelta)
            {
                firstLine = false;
                insertFgPel = false;
            }

            uint code = ExtractCodeId(src[srcPos]);

            if (code is RegularBgRun or MegaMegaBgRun)
            {
                if (!TryExtractRunLength(code, src[srcPos..], out int runLength, out int advance))
                    return false;
                srcPos += advance;

                if ((insertFgPel && runLength == 0) || !EnsurePixelCapacity(dstPos, dst.Length, runLength, pixelSize))
                    return false;
                for (int i = 0; i < runLength; i++)
                {
                    uint above = dstPos < rowDelta ? 0u : ReadPixelAt(dst, dstPos - rowDelta, pixelSize);
                    WritePixel(dst, ref dstPos, pixelSize, insertFgPel && i == 0 ? above ^ fgPel : above);
                }

                insertFgPel = true;
                continue;
            }

            insertFgPel = false;

            switch (code)
            {
                case RegularFgRun:
                case MegaMegaFgRun:
                case LiteSetFgFgRun:
                case MegaMegaSetFgRun:
                {
                    if (!TryExtractRunLength(code, src[srcPos..], out int runLength, out int advance))
                        return false;
                    srcPos += advance;

                    if (code is LiteSetFgFgRun or MegaMegaSetFgRun)
                    {
                        if (src.Length - srcPos < pixelSize)
                            return false;
                        fgPel = ReadPixelAdvance(src, ref srcPos, pixelSize);
                    }

                    if (!EnsurePixelCapacity(dstPos, dst.Length, runLength, pixelSize))
                        return false;

                    for (int i = 0; i < runLength; i++)
                    {
                        uint above = dstPos < rowDelta ? 0u : ReadPixelAt(dst, dstPos - rowDelta, pixelSize);
                        WritePixel(dst, ref dstPos, pixelSize, above ^ fgPel);
                    }
                    break;
                }

                case LiteDitheredRun:
                case MegaMegaDitheredRun:
                {
                    if (!TryExtractRunLength(code, src[srcPos..], out int runLength, out int advance))
                        return false;
                    srcPos += advance;

                    if (src.Length - srcPos < pixelSize * 2)
                        return false;
                    uint pixelA = ReadPixelAdvance(src, ref srcPos, pixelSize);
                    uint pixelB = ReadPixelAdvance(src, ref srcPos, pixelSize);

                    if (!EnsurePixelCapacity(dstPos, dst.Length, (long)runLength * 2L, pixelSize))
                        return false;

                    for (int i = 0; i < runLength; i++)
                    {
                        WritePixel(dst, ref dstPos, pixelSize, pixelA);
                        WritePixel(dst, ref dstPos, pixelSize, pixelB);
                    }
                    break;
                }

                case RegularColorRun:
                case MegaMegaColorRun:
                {
                    if (!TryExtractRunLength(code, src[srcPos..], out int runLength, out int advance))
                        return false;
                    srcPos += advance;

                    if (src.Length - srcPos < pixelSize)
                        return false;
                    uint pixelA = ReadPixelAdvance(src, ref srcPos, pixelSize);

                    if (!EnsurePixelCapacity(dstPos, dst.Length, runLength, pixelSize))
                        return false;

                    for (int i = 0; i < runLength; i++)
                        WritePixel(dst, ref dstPos, pixelSize, pixelA);
                    break;
                }

                case RegularFgBgImage:
                case MegaMegaFgBgImage:
                case LiteSetFgFgBgImage:
                case MegaMegaSetFgBgImage:
                {
                    if (!TryExtractRunLength(code, src[srcPos..], out int runLength, out int advance))
                        return false;
                    srcPos += advance;

                    if (code is LiteSetFgFgBgImage or MegaMegaSetFgBgImage)
                    {
                        if (src.Length - srcPos < pixelSize)
                            return false;
                        fgPel = ReadPixelAdvance(src, ref srcPos, pixelSize);
                    }

                    if (src.Length - srcPos < runLength / 8)
                        return false;

                    while (runLength > 8)
                    {
                        byte bitmask = src[srcPos++];
                        if (!WriteFgBgImageChunk(dst, ref dstPos, rowDelta, pixelSize, bitmask, fgPel, cBits: 8))
                            return false;
                        runLength -= 8;
                    }

                    if (runLength > 0)
                    {
                        if (srcPos >= src.Length)
                            return false;
                        byte bitmask = src[srcPos++];
                        if (!WriteFgBgImageChunk(dst, ref dstPos, rowDelta, pixelSize, bitmask, fgPel, runLength))
                            return false;
                    }
                    break;
                }

                case RegularColorImage:
                case MegaMegaColorImage:
                {
                    if (!TryExtractRunLength(code, src[srcPos..], out int runLength, out int advance))
                        return false;
                    srcPos += advance;

                    if (!EnsurePixelCapacity(dstPos, dst.Length, runLength, pixelSize))
                        return false;
                    if (!EnsurePixelCapacity(srcPos, src.Length, runLength, pixelSize))
                        return false;

                    for (int i = 0; i < runLength; i++)
                    {
                        uint p = ReadPixelAdvance(src, ref srcPos, pixelSize);
                        WritePixel(dst, ref dstPos, pixelSize, p);
                    }
                    break;
                }

                case SpecialFgBg1:
                {
                    srcPos++;
                    if (!WriteFgBgImageChunk(dst, ref dstPos, rowDelta, pixelSize, MaskSpecialFgBg1, fgPel, cBits: 8))
                        return false;
                    break;
                }

                case SpecialFgBg2:
                {
                    srcPos++;
                    if (!WriteFgBgImageChunk(dst, ref dstPos, rowDelta, pixelSize, MaskSpecialFgBg2, fgPel, cBits: 8))
                        return false;
                    break;
                }

                case SpecialWhite:
                {
                    srcPos++;
                    if (!EnsurePixelCapacity(dstPos, dst.Length, 1, pixelSize))
                        return false;
                    WritePixel(dst, ref dstPos, pixelSize, whitePixel);
                    break;
                }

                case SpecialBlack:
                {
                    srcPos++;
                    if (!EnsurePixelCapacity(dstPos, dst.Length, 1, pixelSize))
                        return false;
                    WritePixel(dst, ref dstPos, pixelSize, 0u);
                    break;
                }

                default:
                    return false;
            }
        }

        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool WriteFgBgImageChunk(
        Span<byte> dst,
        ref int dstPos,
        int rowDelta,
        int pixelSize,
        byte bitmask,
        uint fgPel,
        int cBits)
    {
        if (cBits <= 0 || cBits > 8 || !EnsurePixelCapacity(dstPos, dst.Length, cBits, pixelSize))
            return false;

        byte mask = 0x01;
        for (int i = 0; i < cBits; i++)
        {
            uint above = dstPos < rowDelta ? 0u : ReadPixelAt(dst, dstPos - rowDelta, pixelSize);
            WritePixel(dst, ref dstPos, pixelSize, (bitmask & mask) != 0 ? above ^ fgPel : above);
            mask <<= 1;
        }
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint ExtractCodeId(byte hdr)
    {
        if ((hdr & 0xC0u) != 0xC0u)
            return (uint)(hdr >> 5);
        if ((hdr & 0xF0u) == 0xF0u)
            return hdr;
        return (uint)(hdr >> 4);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryExtractRunLength(uint code, ReadOnlySpan<byte> s, out int runLength, out int advance)
    {
        runLength = 0;
        advance = 0;
        if (s.IsEmpty)
            return false;

        switch (code)
        {
            case RegularFgBgImage:
            {
                int rl = s[0] & MaskRegularRunLength;
                if (rl == 0)
                {
                    if (s.Length < 2)
                        return false;
                    runLength = s[1] + 1;
                    advance = 2;
                }
                else
                {
                    runLength = rl * 8;
                    advance = 1;
                }
                return true;
            }

            case LiteSetFgFgBgImage:
            {
                int rl = s[0] & MaskLiteRunLength;
                if (rl == 0)
                {
                    if (s.Length < 2)
                        return false;
                    runLength = s[1] + 1;
                    advance = 2;
                }
                else
                {
                    runLength = rl * 8;
                    advance = 1;
                }
                return true;
            }

            case RegularBgRun:
            case RegularFgRun:
            case RegularColorRun:
            case RegularColorImage:
            {
                int rl = s[0] & MaskRegularRunLength;
                if (rl == 0)
                {
                    if (s.Length < 2)
                        return false;
                    runLength = s[1] + 32;
                    advance = 2;
                }
                else
                {
                    runLength = rl;
                    advance = 1;
                }
                return true;
            }

            case LiteSetFgFgRun:
            case LiteDitheredRun:
            {
                int rl = s[0] & MaskLiteRunLength;
                if (rl == 0)
                {
                    if (s.Length < 2)
                        return false;
                    runLength = s[1] + 16;
                    advance = 2;
                }
                else
                {
                    runLength = rl;
                    advance = 1;
                }
                return true;
            }

            case MegaMegaBgRun:
            case MegaMegaFgRun:
            case MegaMegaSetFgRun:
            case MegaMegaDitheredRun:
            case MegaMegaColorRun:
            case MegaMegaFgBgImage:
            case MegaMegaSetFgBgImage:
            case MegaMegaColorImage:
            {
                if (s.Length < 3)
                    return false;
                runLength = BinaryPrimitives.ReadUInt16LittleEndian(s[1..3]);
                advance = 3;
                return true;
            }

            default:
                return false;
        }
    }
}

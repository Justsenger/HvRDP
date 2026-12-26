using System.Buffers.Binary;
using System.Runtime.CompilerServices;

namespace HvRDP.Codecs;

/// <summary>
/// Interleaved RLE bitmap decoder and 8/15/16/24/32-bpp BGRA32 pixel converter.
/// </summary>
internal sealed partial class RleBitmapDecoder
{
    private const uint RegularBgRun = 0x00;
    private const uint RegularFgRun = 0x01;
    private const uint RegularFgBgImage = 0x02;
    private const uint RegularColorRun = 0x03;
    private const uint RegularColorImage = 0x04;

    private const uint LiteSetFgFgRun = 0x0C;
    private const uint LiteSetFgFgBgImage = 0x0D;
    private const uint LiteDitheredRun = 0x0E;

    private const uint MegaMegaBgRun = 0xF0;
    private const uint MegaMegaFgRun = 0xF1;
    private const uint MegaMegaFgBgImage = 0xF2;
    private const uint MegaMegaColorRun = 0xF3;
    private const uint MegaMegaColorImage = 0xF4;
    private const uint MegaMegaSetFgRun = 0xF6;
    private const uint MegaMegaSetFgBgImage = 0xF7;
    private const uint MegaMegaDitheredRun = 0xF8;

    private const uint SpecialFgBg1 = 0xF9;
    private const uint SpecialFgBg2 = 0xFA;
    private const uint SpecialWhite = 0xFD;
    private const uint SpecialBlack = 0xFE;

    private const byte MaskSpecialFgBg1 = 0x03;
    private const byte MaskSpecialFgBg2 = 0x05;
    private const byte MaskRegularRunLength = 0x1F;
    private const byte MaskLiteRunLength = 0x0F;

    private byte[] _scratch = [];

    public bool TryDecompressToBgra32(
        ReadOnlySpan<byte> src,
        int srcWidth,
        int srcHeight,
        int bpp,
        Span<byte> dst,
        int dstStride,
        int dstX,
        int dstY,
        int dstWidth,
        int dstHeight,
        bool flipVertical = true,
        bool keepDstAlpha = false,
        ReadOnlySpan<uint> paletteBgra32 = default)
    {
        if (src.IsEmpty || dst.IsEmpty)
            return false;
        if (srcWidth <= 0 || srcHeight <= 0 || srcWidth > HvRdpLimits.MaxSurfaceDimension || srcHeight > HvRdpLimits.MaxSurfaceDimension)
            return false;
        if (dstWidth <= 0 || dstHeight <= 0 || dstX < 0 || dstY < 0 || dstX >= dstWidth || dstY >= dstHeight)
            return false;

        int bytesPerPixel = bpp switch
        {
            24 => 3,
            16 or 15 => 2,
            8 => 1,
            _ => 0,
        };
        if (bytesPerPixel == 0)
            return false;

        long rawBytesLong = (long)srcWidth * bytesPerPixel * srcHeight;
        if (rawBytesLong <= 0 || rawBytesLong > HvRdpLimits.MaxFrameBufferBytes)
            return false;

        int rawBytes = (int)rawBytesLong;
        if (_scratch.Length < rawBytes)
            _scratch = new byte[rawBytes];

        Span<byte> raw = _scratch.AsSpan(0, rawBytes);
        raw.Clear();

        int rowDelta = srcWidth * bytesPerPixel;
        bool ok = bytesPerPixel switch
        {
            3 => DecompressCore(src, raw, rowDelta, pixelSize: 3, whitePixel: 0x00FFFFFFu),
            2 => DecompressCore(src, raw, rowDelta, pixelSize: 2, whitePixel: 0x0000FFFFu),
            1 => DecompressCore(src, raw, rowDelta, pixelSize: 1, whitePixel: 0x000000FFu),
            _ => false,
        };
        if (!ok)
            return false;

        int copyW = Math.Min(srcWidth, dstWidth - dstX);
        int copyH = Math.Min(srcHeight, dstHeight - dstY);
        return TryConvertRawToBgra32(
            raw,
            rowDelta,
            srcWidth,
            srcHeight,
            bpp,
            dst,
            dstStride,
            dstX,
            dstY,
            copyW,
            copyH,
            flipVertical,
            keepDstAlpha,
            paletteBgra32);
    }

    public static bool TryConvertUncompressedToBgra32(
        ReadOnlySpan<byte> src,
        int srcWidth,
        int srcHeight,
        int bpp,
        Span<byte> dst,
        int dstStride,
        int dstX,
        int dstY,
        int copyWidth,
        int copyHeight,
        bool flipVertical = true,
        bool keepDstAlpha = false,
        ReadOnlySpan<uint> paletteBgra32 = default)
    {
        if (srcWidth <= 0 || srcHeight <= 0 || copyWidth <= 0 || copyHeight <= 0)
            return false;
        if (srcWidth > HvRdpLimits.MaxSurfaceDimension || srcHeight > HvRdpLimits.MaxSurfaceDimension)
            return false;

        int bytesPerPixel = bpp switch
        {
            32 => 4,
            24 => 3,
            16 or 15 => 2,
            8 => 1,
            _ => 0,
        };
        if (bytesPerPixel == 0)
            return false;

        int srcStride = srcWidth * bytesPerPixel;
        int alignedStride = (srcStride + 3) & ~3;
        if (src.Length == (long)alignedStride * srcHeight)
            srcStride = alignedStride;
        if ((long)srcStride * srcHeight > src.Length)
            return false;

        return TryConvertRawToBgra32(
            src,
            srcStride,
            srcWidth,
            srcHeight,
            bpp,
            dst,
            dstStride,
            dstX,
            dstY,
            Math.Min(copyWidth, srcWidth),
            Math.Min(copyHeight, srcHeight),
            flipVertical,
            keepDstAlpha,
            paletteBgra32);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool EnsurePixelCapacity(int pos, int limit, long pixelCount, int pixelSize)
    {
        if (pixelCount < 0 || pos < 0 || pos > limit)
            return false;
        return pixelCount * pixelSize <= (long)(limit - pos);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint ReadPixelAt(ReadOnlySpan<byte> buf, int pos, int pixelSize) =>
        pixelSize switch
        {
            3 => (uint)buf[pos] | ((uint)buf[pos + 1] << 8) | ((uint)buf[pos + 2] << 16),
            2 => (uint)buf[pos] | ((uint)buf[pos + 1] << 8),
            _ => buf[pos],
        };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint ReadPixelAdvance(ReadOnlySpan<byte> buf, ref int pos, int pixelSize)
    {
        uint val = ReadPixelAt(buf, pos, pixelSize);
        pos += pixelSize;
        return val;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WritePixel(Span<byte> buf, ref int pos, int pixelSize, uint val)
    {
        switch (pixelSize)
        {
            case 3:
                buf[pos] = (byte)val;
                buf[pos + 1] = (byte)(val >> 8);
                buf[pos + 2] = (byte)(val >> 16);
                pos += 3;
                break;
            case 2:
                buf[pos] = (byte)val;
                buf[pos + 1] = (byte)(val >> 8);
                pos += 2;
                break;
            default:
                buf[pos++] = (byte)val;
                break;
        }
    }

    private static bool TryConvertRawToBgra32(
        ReadOnlySpan<byte> raw,
        int srcStride,
        int srcWidth,
        int srcHeight,
        int bpp,
        Span<byte> dst,
        int dstStride,
        int dstX,
        int dstY,
        int copyW,
        int copyH,
        bool flipVertical,
        bool keepDstAlpha,
        ReadOnlySpan<uint> paletteBgra32)
    {
        if (copyW <= 0 || copyH <= 0 || copyW > srcWidth || copyH > srcHeight)
            return false;
        if (!CheckedRect.TryComputeBufferWindow(dstX, dstY, copyW, copyH, dstStride, dst.Length, out _, out _))
            return false;

        for (int y = 0; y < copyH; y++)
        {
            int srcY = flipVertical ? (srcHeight - 1 - y) : y;
            ReadOnlySpan<byte> sRow = raw.Slice(srcY * srcStride, srcStride);
            Span<byte> dRow = dst.Slice((dstY + y) * dstStride + dstX * 4, copyW * 4);

            switch (bpp)
            {
                case 32:
                {
                    if (!keepDstAlpha)
                    {
                        sRow[..(copyW * 4)].CopyTo(dRow);
                        for (int x = 0; x < copyW; x++)
                            dRow[x * 4 + 3] = 0xFF;
                    }
                    else
                    {
                        for (int x = 0; x < copyW; x++)
                        {
                            dRow[x * 4 + 0] = sRow[x * 4 + 0];
                            dRow[x * 4 + 1] = sRow[x * 4 + 1];
                            dRow[x * 4 + 2] = sRow[x * 4 + 2];
                        }
                    }
                    break;
                }

                case 24:
                {
                    for (int x = 0; x < copyW; x++)
                    {
                        dRow[x * 4 + 0] = sRow[x * 3 + 0];
                        dRow[x * 4 + 1] = sRow[x * 3 + 1];
                        dRow[x * 4 + 2] = sRow[x * 3 + 2];
                        if (!keepDstAlpha)
                            dRow[x * 4 + 3] = 0xFF;
                    }
                    break;
                }

                case 16:
                {
                    for (int x = 0; x < copyW; x++)
                    {
                        uint c = BinaryPrimitives.ReadUInt16LittleEndian(sRow.Slice(x * 2, 2));
                        uint r5 = (c >> 11) & 0x1Fu;
                        uint g6 = (c >> 5) & 0x3Fu;
                        uint b5 = c & 0x1Fu;

                        uint r8 = (r5 << 3) + (r5 >> 2);
                        uint g8 = (g6 << 2) | (g6 >> 4);
                        uint b8 = (b5 << 3) + (b5 >> 2);

                        dRow[x * 4 + 0] = (byte)(b8 > 255u ? 255u : b8);
                        dRow[x * 4 + 1] = (byte)(g8 > 255u ? 255u : g8);
                        dRow[x * 4 + 2] = (byte)(r8 > 255u ? 255u : r8);
                        if (!keepDstAlpha)
                            dRow[x * 4 + 3] = 0xFF;
                    }
                    break;
                }

                case 15:
                {
                    for (int x = 0; x < copyW; x++)
                    {
                        uint c = (uint)(BinaryPrimitives.ReadUInt16LittleEndian(sRow.Slice(x * 2, 2)) & 0x7FFF);
                        uint r5 = (c >> 10) & 0x1Fu;
                        uint g5 = (c >> 5) & 0x1Fu;
                        uint b5 = c & 0x1Fu;

                        uint r8 = (r5 << 3) + (r5 >> 2);
                        uint g8 = (g5 << 3) + (g5 >> 2);
                        uint b8 = (b5 << 3) + (b5 >> 2);

                        dRow[x * 4 + 0] = (byte)(b8 > 255u ? 255u : b8);
                        dRow[x * 4 + 1] = (byte)(g8 > 255u ? 255u : g8);
                        dRow[x * 4 + 2] = (byte)(r8 > 255u ? 255u : r8);
                        if (!keepDstAlpha)
                            dRow[x * 4 + 3] = 0xFF;
                    }
                    break;
                }

                case 8:
                {
                    for (int x = 0; x < copyW; x++)
                    {
                        byte idx = sRow[x];
                        uint bgra = idx < paletteBgra32.Length
                            ? paletteBgra32[idx]
                            : (0xFF000000u | ((uint)idx << 16) | ((uint)idx << 8) | idx);

                        dRow[x * 4 + 0] = (byte)bgra;
                        dRow[x * 4 + 1] = (byte)(bgra >> 8);
                        dRow[x * 4 + 2] = (byte)(bgra >> 16);
                        if (!keepDstAlpha)
                            dRow[x * 4 + 3] = 0xFF;
                    }
                    break;
                }

                default:
                    return false;
            }
        }

        return true;
    }
}

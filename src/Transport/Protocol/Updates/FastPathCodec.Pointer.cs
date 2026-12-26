using System.Buffers.Binary;
using HvRDP.Memory;

namespace HvRDP.Protocol;

internal sealed partial class FastPathCodec
{
    private void ParseColorOrNewPointer(ReadOnlySpan<byte> s, ushort explicitXorBpp, bool isLarge, IFastPathUpdateSink sink)
    {
        int minHeader = isLarge ? 18 : 14;
        if (s.Length < minHeader)
            throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Truncated Pointer attribute header.");

        ushort cacheIndex = BinaryPrimitives.ReadUInt16LittleEndian(s[0..2]);
        ushort hotX = BinaryPrimitives.ReadUInt16LittleEndian(s[2..4]);
        ushort hotY = BinaryPrimitives.ReadUInt16LittleEndian(s[4..6]);
        ushort width = BinaryPrimitives.ReadUInt16LittleEndian(s[6..8]);
        ushort height = BinaryPrimitives.ReadUInt16LittleEndian(s[8..10]);

        uint lenAnd;
        uint lenXor;
        int pos;
        if (isLarge)
        {
            lenAnd = BinaryPrimitives.ReadUInt32LittleEndian(s[10..14]);
            lenXor = BinaryPrimitives.ReadUInt32LittleEndian(s[14..18]);
            pos = 18;
        }
        else
        {
            lenAnd = BinaryPrimitives.ReadUInt16LittleEndian(s[10..12]);
            lenXor = BinaryPrimitives.ReadUInt16LittleEndian(s[12..14]);
            pos = 14;
        }

        if (width == 0 || height == 0 || width > HvRdpLimits.MaxCursorDimension || height > HvRdpLimits.MaxCursorDimension)
            throw new HvRdpProtocolException(HvRdpErrorCode.QuotaExceeded, $"Pointer dimensions {width}x{height} violate [1..{HvRdpLimits.MaxCursorDimension}].");

        if (explicitXorBpp is not (1 or 15 or 16 or 24 or 32))
            throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, $"Unsupported pointer xorBpp {explicitXorBpp}.");

        if ((ulong)lenXor + lenAnd > (ulong)(s.Length - pos))
            throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Pointer XOR/AND masks exceed PDU length.");

        ReadOnlySpan<byte> xorMask = s.Slice(pos, (int)lenXor);
        ReadOnlySpan<byte> andMask = s.Slice(pos + (int)lenXor, (int)lenAnd);

        if (hotX >= width)
            hotX = 0;
        if (hotY >= height)
            hotY = 0;

        byte[] bgra = ConvertPointerMasksToBgra32(width, height, explicitXorBpp, xorMask, andMask);
        var img = new DecodedPointerImage(width, height, hotX, hotY, bgra);

        if (cacheIndex < _pointerCache.Length)
            _pointerCache[cacheIndex] = img;

        sink.OnPointerShape(img);
    }

    internal static byte[] ConvertPointerMasksToBgra32(
        int width,
        int height,
        int xorBpp,
        ReadOnlySpan<byte> xorMask,
        ReadOnlySpan<byte> andMask)
    {
        int andStep = (width + 7) / 8;
        andStep += andStep & 1;

        int xorStep = xorBpp == 1
            ? andStep
            : ((width * ((xorBpp + 7) / 8)) + 1) & ~1;

        if (xorMask.Length < xorStep * height)
            throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Pointer xorMask buffer smaller than required scanlines.");
        if (!andMask.IsEmpty && andMask.Length < andStep * height)
            throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Pointer andMask buffer smaller than required scanlines.");

        byte[] dst = new byte[width * height * 4];
        bool bottomUp = xorBpp != 1;

        bool hasAnyAlpha32 = false;
        if (xorBpp == 32)
        {
            for (int y = 0; y < height && !hasAnyAlpha32; y++)
            {
                ReadOnlySpan<byte> row = xorMask.Slice(y * xorStep, width * 4);
                for (int i = 3; i < row.Length; i += 4)
                {
                    if (row[i] != 0)
                    {
                        hasAnyAlpha32 = true;
                        break;
                    }
                }
            }
        }

        for (int y = 0; y < height; y++)
        {
            int srcY = bottomUp ? (height - 1 - y) : y;
            ReadOnlySpan<byte> xorRow = xorMask.Slice(srcY * xorStep, xorStep);
            ReadOnlySpan<byte> andRow = andMask.IsEmpty ? ReadOnlySpan<byte>.Empty : andMask.Slice(srcY * andStep, andStep);
            Span<byte> dstRow = dst.AsSpan(y * width * 4, width * 4);

            for (int x = 0; x < width; x++)
            {
                bool andBit = !andRow.IsEmpty && ((andRow[x >> 3] & (0x80 >> (x & 7))) != 0);
                byte b, g, r, a;

                if (xorBpp == 1)
                {
                    bool xorBit = (xorRow[x >> 3] & (0x80 >> (x & 7))) != 0;
                    if (!andBit && !xorBit)
                    {
                        b = g = r = 0;
                        a = 255;
                    }
                    else if (!andBit && xorBit)
                    {
                        b = g = r = 255;
                        a = 255;
                    }
                    else if (andBit && !xorBit)
                    {
                        b = g = r = a = 0;
                    }
                    else
                    {
                        byte fill = ((x + y) & 1) != 0 ? (byte)0 : (byte)255;
                        b = g = r = fill;
                        a = 255;
                    }
                }
                else if (xorBpp == 32)
                {
                    int sx = x * 4;
                    b = xorRow[sx];
                    g = xorRow[sx + 1];
                    r = xorRow[sx + 2];
                    byte srcA = xorRow[sx + 3];

                    if (hasAnyAlpha32)
                    {
                        if (andBit && srcA == 0 && r == 255 && g == 255 && b == 255)
                        {
                            byte fill = ((x + y) & 1) != 0 ? (byte)0 : (byte)255;
                            b = g = r = fill;
                            a = 255;
                        }
                        else if (andBit && srcA == 255 && (r | g | b) == 0)
                        {
                            b = g = r = a = 0;
                        }
                        else
                        {
                            a = srcA;
                        }
                    }
                    else
                    {
                        if (!andBit)
                        {
                            a = 255;
                        }
                        else if (r == 255 && g == 255 && b == 255)
                        {
                            byte fill = ((x + y) & 1) != 0 ? (byte)0 : (byte)255;
                            b = g = r = fill;
                            a = 255;
                        }
                        else
                        {
                            b = g = r = a = 0;
                        }
                    }
                }
                else if (xorBpp == 24)
                {
                    int sx = x * 3;
                    b = xorRow[sx];
                    g = xorRow[sx + 1];
                    r = xorRow[sx + 2];

                    if (!andBit)
                    {
                        a = 255;
                    }
                    else if (r == 255 && g == 255 && b == 255)
                    {
                        byte fill = ((x + y) & 1) != 0 ? (byte)0 : (byte)255;
                        b = g = r = fill;
                        a = 255;
                    }
                    else
                    {
                        b = g = r = a = 0;
                    }
                }
                else // 15 / 16 bpp (RGB555 for Windows Server compatibility)
                {
                    ushort px = BinaryPrimitives.ReadUInt16LittleEndian(xorRow.Slice(x * 2, 2));
                    uint r5 = (uint)((px >> 10) & 0x1F);
                    uint g5 = (uint)((px >> 5) & 0x1F);
                    uint b5 = (uint)(px & 0x1F);
                    r = (byte)((r5 << 3) | (r5 >> 2));
                    g = (byte)((g5 << 3) | (g5 >> 2));
                    b = (byte)((b5 << 3) | (b5 >> 2));

                    if (!andBit)
                    {
                        a = 255;
                    }
                    else if (r == 255 && g == 255 && b == 255)
                    {
                        byte fill = ((x + y) & 1) != 0 ? (byte)0 : (byte)255;
                        b = g = r = fill;
                        a = 255;
                    }
                    else
                    {
                        b = g = r = a = 0;
                    }
                }

                int dx = x * 4;
                dstRow[dx] = b;
                dstRow[dx + 1] = g;
                dstRow[dx + 2] = r;
                dstRow[dx + 3] = a;
            }
        }

        return dst;
    }

    private static void WritePointer(Span<byte> dst, byte tag, ushort flags, ushort x, ushort y)
    {
        dst[0] = (byte)(tag << 5);
        BinaryPrimitives.WriteUInt16LittleEndian(dst[1..], flags);
        BinaryPrimitives.WriteUInt16LittleEndian(dst[3..], x);
        BinaryPrimitives.WriteUInt16LittleEndian(dst[5..], y);
    }

    private static ushort BuildMousePointerFlags(in OutboundCommand cmd)
    {
        if (cmd.Wheel != 0) return (ushort)(PtrFlagsWheel | (cmd.Wheel & 0x1ff));
        if (cmd.HorizontalWheel != 0) return (ushort)(PtrFlagsHWheel | (cmd.HorizontalWheel & 0x1ff));
        int button = cmd.Button switch
        {
            HvRdpPointerButton.Left => PtrFlagsButton1,
            HvRdpPointerButton.Right => PtrFlagsButton2,
            HvRdpPointerButton.Middle => PtrFlagsButton3,
            HvRdpPointerButton.XButton1 => 1,
            HvRdpPointerButton.XButton2 => 2,
            _ => PtrFlagsMove,
        };
        return (ushort)(button | (cmd.Down ? PtrFlagsDown : 0));
    }

    private static DecodedPointerImage BuildDefaultArrowCursor()
    {
        string[] rows =
        [
            "X...........",
            "XX..........",
            "XOX.........",
            "XOOX........",
            "XOOOX.......",
            "XOOOOX......",
            "XOOOOOX.....",
            "XOOOOOOX....",
            "XOOOOOOOX...",
            "XOOOOOOOOX..",
            "XOOOOOXXXXX.",
            "XOOXOOX.....",
            "XOX.XOOX....",
            "XX..XOOX....",
            "X....XOOX...",
            ".....XOOX...",
            "......XX....",
        ];

        int h = rows.Length;
        int w = rows[0].Length;
        byte[] px = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                char c = rows[y][x];
                int idx = (y * w + x) * 4;
                if (c == 'X')
                {
                    px[idx + 3] = 255;
                }
                else if (c == 'O')
                {
                    px[idx] = 255;
                    px[idx + 1] = 255;
                    px[idx + 2] = 255;
                    px[idx + 3] = 255;
                }
            }
        }
        return new DecodedPointerImage(w, h, 0, 0, px);
    }
}

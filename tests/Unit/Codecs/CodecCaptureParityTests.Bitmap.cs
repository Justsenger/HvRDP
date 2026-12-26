using System.Buffers;
using System.Buffers.Binary;

namespace HvRDP.Tests;

public sealed partial class CodecCaptureParityTests
{
    private static byte[] BuildDeterministicRle16Packet(out byte[] expectedBgra)
    {
        // 16x16 16-bpp RGB565 using REGULAR_COLOR_IMAGE (code 0x04, len=0 -> next byte + 32 = 256 pixels -> byte=224)
        ushort[] raw16 = new ushort[256];
        byte[] stream = new byte[2 + 512];
        stream[0] = 0x04 << 5; // REGULAR_COLOR_IMAGE, len=0 escape
        stream[1] = 224;       // 224 + 32 = 256 pixels

        for (int i = 0; i < 256; i++)
        {
            ushort c = (ushort)(((i * 7919) + 0x1357) & 0xFFFF);
            raw16[i] = c;
            BinaryPrimitives.WriteUInt16LittleEndian(stream.AsSpan(2 + i * 2, 2), c);
        }

        expectedBgra = new byte[16 * 16 * 4];
        for (int y = 0; y < 16; y++)
        {
            int srcY = 15 - y; // bottom-up flip
            for (int x = 0; x < 16; x++)
            {
                uint c = raw16[srcY * 16 + x];
                uint r5 = (c >> 11) & 0x1Fu;
                uint g6 = (c >> 5) & 0x3Fu;
                uint b5 = c & 0x1Fu;
                int off = (y * 16 + x) * 4;
                expectedBgra[off + 0] = (byte)Math.Min(255u, (b5 << 3) + (b5 >> 2));
                expectedBgra[off + 1] = (byte)(g6 * 4 + g6 / 16);
                expectedBgra[off + 2] = (byte)Math.Min(255u, (r5 << 3) + (r5 >> 2));
                expectedBgra[off + 3] = 0xFF;
            }
        }

        return stream;
    }

    private static byte[] BuildDeterministicPlanarYCoCgRlePacket(out byte[] expectedBgra)
    {
        // 17x9 YCoCg cll=3 (cllShift=2), CS=1, RLE=1, Alpha=1 (hdr = 0x18 | 0x03 = 0x1B)
        const int w = 17, h = 9;
        const int subW = 9, subH = 5;
        byte[] aPlane = new byte[w * h];
        byte[] yPlane = new byte[w * h];
        byte[] coSub = new byte[subW * subH];
        byte[] cgSub = new byte[subW * subH];

        for (int i = 0; i < w * h; i++)
        {
            aPlane[i] = (byte)(200 + (i % 56));
            yPlane[i] = (byte)(70 + (i * 11) % 130);
        }
        for (int i = 0; i < subW * subH; i++)
        {
            coSub[i] = (byte)(sbyte)(-7 + (i % 15));
            cgSub[i] = (byte)(sbyte)(6 - (i % 13));
        }

        var writer = new ArrayBufferWriter<byte>(1024);
        writer.GetSpan(1)[0] = 0x1B;
        writer.Advance(1);

        WritePlanarRleLiteralPlane(writer, aPlane, w, h);
        WritePlanarRleLiteralPlane(writer, yPlane, w, h);
        WritePlanarRleLiteralPlane(writer, coSub, subW, subH);
        WritePlanarRleLiteralPlane(writer, cgSub, subW, subH);

        expectedBgra = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                short yVal = yPlane[y * w + x];
                int sIdx = (y / 2) * subW + (x / 2);
                short co = (short)(sbyte)(coSub[sIdx] << 2);
                short cg = (short)(sbyte)(cgSub[sIdx] << 2);
                short t = (short)(yVal - cg);
                int off = (y * w + x) * 4;
                // This packet includes the alpha plane, so positive Co adds red.
                expectedBgra[off + 0] = ClampByte(t - co);
                expectedBgra[off + 1] = ClampByte(yVal + cg);
                expectedBgra[off + 2] = ClampByte(t + co);
                expectedBgra[off + 3] = aPlane[y * w + x];
            }
        }

        return writer.WrittenSpan.ToArray();
    }

    private static void WritePlanarRleLiteralPlane(IBufferWriter<byte> writer, ReadOnlySpan<byte> plane, int w, int h)
    {
        for (int y = 0; y < h; y++)
        {
            int x = 0;
            while (x < w)
            {
                int chunk = Math.Min(15, w - x);
                Span<byte> seg = writer.GetSpan(1 + chunk);
                seg[0] = (byte)(chunk << 4); // cRawBytes = chunk, nRunLength = 0
                for (int i = 0; i < chunk; i++)
                {
                    byte cur = plane[y * w + x + i];
                    if (y == 0)
                    {
                        seg[1 + i] = cur;
                    }
                    else
                    {
                        byte prev = plane[(y - 1) * w + x + i];
                        int diff = (sbyte)(cur - prev);
                        seg[1 + i] = diff < 0 ? (byte)(((-diff - 1) << 1) | 1) : (byte)(diff << 1);
                    }
                }
                writer.Advance(1 + chunk);
                x += chunk;
            }
        }
    }

    private static byte[] BuildDeterministicNsCodec420RlePacket(out byte[] expectedBgra)
    {
        const int w = 19, h = 11;
        const int tempW = 24, tempH = 12;
        const byte cll = 2; // shift = 1

        byte[] yPlane = new byte[tempW * h];
        byte[] coPlane = new byte[(tempW >> 1) * (tempH >> 1)];
        byte[] cgPlane = new byte[(tempW >> 1) * (tempH >> 1)];
        byte[] aPlane = new byte[w * h];

        for (int i = 0; i < yPlane.Length; i++)
            yPlane[i] = (byte)(50 + (i * 13) % 160);
        for (int i = 0; i < 12; i++)
            yPlane[i] = 0x77; // compressible run
        for (int i = 0; i < coPlane.Length; i++)
        {
            coPlane[i] = (byte)(sbyte)(-15 + (i * 3) % 30);
            cgPlane[i] = (byte)(sbyte)(14 - (i * 5) % 28);
        }
        for (int i = 0; i < aPlane.Length; i++)
            aPlane[i] = (byte)(180 + (i % 76));

        byte[] yRle = new byte[3 + (yPlane.Length - 12)];
        yRle[0] = 0x77;
        yRle[1] = 0x77;
        yRle[2] = 10; // 10 + 2 = 12
        yPlane.AsSpan(12).CopyTo(yRle.AsSpan(3));

        byte[] pkt = new byte[20 + yRle.Length + coPlane.Length + cgPlane.Length + aPlane.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(pkt.AsSpan(0, 4), (uint)yRle.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(pkt.AsSpan(4, 4), (uint)coPlane.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(pkt.AsSpan(8, 4), (uint)cgPlane.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(pkt.AsSpan(12, 4), (uint)aPlane.Length);
        pkt[16] = cll;
        pkt[17] = 1;

        int pos = 20;
        yRle.CopyTo(pkt.AsSpan(pos)); pos += yRle.Length;
        coPlane.CopyTo(pkt.AsSpan(pos)); pos += coPlane.Length;
        cgPlane.CopyTo(pkt.AsSpan(pos)); pos += cgPlane.Length;
        aPlane.CopyTo(pkt.AsSpan(pos));

        expectedBgra = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                short yVal = yPlane[y * tempW + x];
                short co = (short)(sbyte)(coPlane[(y >> 1) * (tempW >> 1) + (x >> 1)] << 1);
                short cg = (short)(sbyte)(cgPlane[(y >> 1) * (tempW >> 1) + (x >> 1)] << 1);
                int off = (y * w + x) * 4;
                expectedBgra[off + 0] = ClampByte(yVal - co - cg);
                expectedBgra[off + 1] = ClampByte(yVal + cg);
                expectedBgra[off + 2] = ClampByte(yVal + co - cg);
                expectedBgra[off + 3] = aPlane[y * w + x];
            }
        }

        return pkt;
    }

    private static byte[] BuildDeterministicClearCodec3LayerPacket(out byte[] expectedBgra)
    {
        // 16x16 ClearCodec:
        // 1) Residual fills all 256 px with (0x22, 0x33, 0x44)
        // 2) Band at x=2..3, y=1..4 (height=4): col 0 miss (yOn=1,yOff=3 -> 2 BGR px), col 1 SHORT_VBAR_CACHE_HIT(0) with yOn=0
        // 3) Raw BGR24 subcodec (id=0) at (8, 8) size 2x2
        expectedBgra = new byte[16 * 16 * 4];
        for (int i = 0; i < 256; i++)
        {
            expectedBgra[i * 4 + 0] = 0x22;
            expectedBgra[i * 4 + 1] = 0x33;
            expectedBgra[i * 4 + 2] = 0x44;
            expectedBgra[i * 4 + 3] = 0xFF;
        }

        // Apply band col 0 (x=2, y=1..4): bkg=(0x10,0x11,0x12), yOn=1 -> y=1:bkg? Wait: local y=0 (<1) is bkg, local y=1..2 is short pixels, local y=3 is bkg!
        SetPixel(expectedBgra, 16, 2, 1, 0x10, 0x11, 0x12);
        SetPixel(expectedBgra, 16, 2, 2, 0xA1, 0xA2, 0xA3);
        SetPixel(expectedBgra, 16, 2, 3, 0xB1, 0xB2, 0xB3);
        SetPixel(expectedBgra, 16, 2, 4, 0x10, 0x11, 0x12);

        // Apply band col 1 (x=3, y=1..4): SHORT_VBAR_CACHE_HIT(0), yOn=0 -> local y=0..1 short pixels, local y=2..3 bkg!
        SetPixel(expectedBgra, 16, 3, 1, 0xA1, 0xA2, 0xA3);
        SetPixel(expectedBgra, 16, 3, 2, 0xB1, 0xB2, 0xB3);
        SetPixel(expectedBgra, 16, 3, 3, 0x10, 0x11, 0x12);
        SetPixel(expectedBgra, 16, 3, 4, 0x10, 0x11, 0x12);

        // Apply Raw BGR24 2x2 at (8, 8)
        SetPixel(expectedBgra, 16, 8, 8, 0xD0, 0xD1, 0xD2);
        SetPixel(expectedBgra, 16, 9, 8, 0xD3, 0xD4, 0xD5);
        SetPixel(expectedBgra, 16, 8, 9, 0xD6, 0xD7, 0xD8);
        SetPixel(expectedBgra, 16, 9, 9, 0xD9, 0xDA, 0xDB);

        byte[] bands =
        [
            2, 0, 3, 0, 1, 0, 4, 0, 0x10, 0x11, 0x12, // band header (11B)
            0x01, 0x03,                               // miss: yOn=1, yOff=3 (0x0301 LE)
            0xA1, 0xA2, 0xA3, 0xB1, 0xB2, 0xB3,       // 2 BGR pixels (6B)
            0x00, 0x40, 0x00,                         // SHORT_VBAR_CACHE_HIT(0) (0x4000 LE), yOn=0
        ];

        byte[] sub =
        [
            8, 0, 8, 0, 2, 0, 2, 0, 12, 0, 0, 0, 0, // 13B header (subcodecId = 0 Raw BGR24)
            0xD0, 0xD1, 0xD2, 0xD3, 0xD4, 0xD5,
            0xD6, 0xD7, 0xD8, 0xD9, 0xDA, 0xDB,
        ];

        byte[] pkt = new byte[14 + 6 + bands.Length + sub.Length];
        pkt[0] = 0; // flags
        pkt[1] = 0; // seqNumber
        BinaryPrimitives.WriteUInt32LittleEndian(pkt.AsSpan(2, 4), 6u);
        BinaryPrimitives.WriteUInt32LittleEndian(pkt.AsSpan(6, 4), (uint)bands.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(pkt.AsSpan(10, 4), (uint)sub.Length);

        pkt[14] = 0x22; pkt[15] = 0x33; pkt[16] = 0x44; pkt[17] = 0xFF;
        BinaryPrimitives.WriteUInt16LittleEndian(pkt.AsSpan(18, 2), 256);
        bands.CopyTo(pkt.AsSpan(20));
        sub.CopyTo(pkt.AsSpan(20 + bands.Length));
        return pkt;
    }
}

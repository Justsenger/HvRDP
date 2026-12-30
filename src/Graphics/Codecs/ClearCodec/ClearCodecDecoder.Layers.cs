using System.Buffers;
using System.Buffers.Binary;

namespace HvRDP.Codecs;

internal sealed partial class ClearCodecDecoder
{
    private bool DecodeLayers(ReadOnlySpan<byte> src, int width, int height, Span<byte> dst,
        int stride, bool keepAlpha, int x, int y, int dstWidth, int dstHeight)
    {
        // A later band/subcodec can fail after an earlier layer has already
        // rendered. Publish the visible window only when all layers succeed.
        int header = (src[0] & FlagGlyphIndex) == 0 ? 2 : 4;
        int w = Math.Min(width, dstWidth - x), h = Math.Min(height, dstHeight - y);
        if (src.Length < header + 12 || w == 0 || h == 0 ||
            ((src[0] & FlagGlyphHit) == 0 && BinaryPrimitives.ReadUInt64LittleEndian(src[(header + 4)..]) == 0))
            return DecodePacket(src, width, height, dst, stride, keepAlpha, x, y, dstWidth, dstHeight);

        long residualBytes = BinaryPrimitives.ReadUInt32LittleEndian(src[header..]);
        long bandBytes = BinaryPrimitives.ReadUInt32LittleEndian(src[(header + 4)..]);
        long subBytes = BinaryPrimitives.ReadUInt32LittleEndian(src[(header + 8)..]);
        if (residualBytes + bandBytes + subBytes > src.Length - header - 12) return false;
        if (!CheckedRect.TryComputeBufferWindow(x, y, w, h, stride, dst.Length, out int start, out int row) ||
            (long)row * h > HvRdpLimits.MaxFrameBufferBytes) return false;
        int length = row * h;
        byte[] storage = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            Span<byte> work = storage.AsSpan(0, length);
            if (residualBytes == 0 || keepAlpha)
                CopyWindow(dst[start..], stride, work, row, row, h);
            if (!DecodePacket(src, width, height, work, row, keepAlpha, 0, 0, w, h)) return false;
            CopyWindow(work, row, dst[start..], stride, row, h);
            return true;
        }
        finally { ArrayPool<byte>.Shared.Return(storage); }
    }

    private static void CopyWindow(ReadOnlySpan<byte> src, int step, Span<byte> dst, int stride, int bytes, int rows)
    {
        if (step == bytes && stride == bytes)
        {
            src[..(bytes * rows)].CopyTo(dst);
            return;
        }
        for (int y = 0; y < rows; y++)
            src.Slice(y * step, bytes).CopyTo(dst[(y * stride)..]);
    }
}

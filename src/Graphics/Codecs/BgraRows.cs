using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace HvRDP.Codecs;

// Callers slice each row to its visible width. No load may touch the next row or its padding.
internal static unsafe class BgraRows
{
    private const uint Alpha = 0xFF000000u;

    internal static void Copy(ReadOnlySpan<byte> source, Span<byte> destination, bool keepAlpha)
    {
        if ((destination.Length & 3) != 0 || source.Length < destination.Length)
            throw new ArgumentException("Incomplete BGRA row.");

        int count = destination.Length / 4;
        fixed (byte* src = source, dst = destination)
        {
            uint* input = (uint*)src, output = (uint*)dst;
            int i = 0;
            if (Vector256.IsHardwareAccelerated)
            {
                var mask = Vector256.Create(Alpha);
                for (; i <= count - 8; i += 8)
                {
                    var alpha = keepAlpha ? Vector256.Load(output + i) & mask : mask;
                    (Vector256.AndNot(Vector256.Load(input + i), mask) | alpha).Store(output + i);
                }
            }
            if (Vector128.IsHardwareAccelerated)
            {
                var mask = Vector128.Create(Alpha);
                for (; i <= count - 4; i += 4)
                {
                    var alpha = keepAlpha ? Vector128.Load(output + i) & mask : mask;
                    (Vector128.AndNot(Vector128.Load(input + i), mask) | alpha).Store(output + i);
                }
            }
            for (; i < count; i++)
                output[i] = (input[i] & ~Alpha) | (keepAlpha ? output[i] & Alpha : Alpha);
        }
    }

    internal static void Fill(Span<byte> destination, uint color, bool keepAlpha)
    {
        if ((destination.Length & 3) != 0) throw new ArgumentException("Incomplete BGRA row.");
        var pixels = MemoryMarshal.Cast<byte, uint>(destination);
        if (!keepAlpha)
        {
            pixels.Fill(color | Alpha);
            return;
        }

        color &= ~Alpha;
        fixed (uint* output = pixels)
        {
            int i = 0;
            if (Vector256.IsHardwareAccelerated)
                for (; i <= pixels.Length - 8; i += 8)
                    ((Vector256.Load(output + i) & Vector256.Create(Alpha)) | Vector256.Create(color)).Store(output + i);
            if (Vector128.IsHardwareAccelerated)
                for (; i <= pixels.Length - 4; i += 4)
                    ((Vector128.Load(output + i) & Vector128.Create(Alpha)) | Vector128.Create(color)).Store(output + i);
            for (; i < pixels.Length; i++) output[i] = (output[i] & Alpha) | color;
        }
    }

    internal static void ExpandBgr24(ReadOnlySpan<byte> source, Span<byte> destination, bool keepAlpha)
    {
        int count = destination.Length / 4;
        if ((destination.Length & 3) != 0 || source.Length < count * 3)
            throw new ArgumentException("Incomplete BGR row.");
        fixed (byte* src = source, dst = destination)
        {
            int i = 0;
            if (Vector128.IsHardwareAccelerated)
            {
                var indices = Vector128.Create((byte)0, 1, 2, 255, 3, 4, 5, 255, 6, 7, 8, 255, 9, 10, 11, 255);
                var mask = Vector128.Create(Alpha).AsByte();
                // Four pixels consume twelve bytes, but an unaligned load reads sixteen.
                for (; i <= count - 4 && i * 3 <= source.Length - 16; i += 4)
                {
                    var colors = Vector128.Shuffle(Vector128.Load(src + i * 3), indices);
                    var alpha = keepAlpha ? Vector128.Load(dst + i * 4) & mask : mask;
                    (colors | alpha).Store(dst + i * 4);
                }
            }
            for (; i < count; i++)
            {
                dst[i * 4] = src[i * 3];
                dst[i * 4 + 1] = src[i * 3 + 1];
                dst[i * 4 + 2] = src[i * 3 + 2];
                if (!keepAlpha) dst[i * 4 + 3] = 255;
            }
        }
    }
}

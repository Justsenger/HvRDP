using System.Buffers.Binary;

namespace HvRDP.Tests.CodecsConformance;

internal sealed class GuardedFrame
{
    internal const int Left = 2, Top = 1;
    internal int Width { get; }
    internal int Height { get; }
    internal int Right => Left + Width;
    internal int Bottom => Top + Height;
    internal int Stride { get; }
    internal byte[] Bytes { get; }
    private readonly byte[] _expected;

    internal GuardedFrame(int width, int height, byte guard = 0xA5)
    {
        Width = width;
        Height = height;
        Stride = Right * 4 + 11;
        Bytes = new byte[Stride * (Bottom + 1)];
        for (int i = 0; i < Bytes.Length; i++)
            Bytes[i] = (i & 1) == 0 ? guard : (byte)~guard;

        // Give each destination lane its own alpha so a shifted copy cannot pass.
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
                Bytes[Offset(x, y) + 3] = (byte)(19 + 57 * x + 91 * y);
        _expected = (byte[])Bytes.Clone();
    }

    private int Offset(int x, int y) => (Top + y) * Stride + (Left + x) * 4;

    internal Span<byte> Row(int y) => Bytes.AsSpan(Offset(0, y), Width * 4);

    internal void Set(int x, int y, uint color, bool keepAlpha = false)
    {
        int p = Offset(x, y);
        if (keepAlpha)
            color = (color & 0xffffff) | (uint)_expected[p + 3] << 24;
        BinaryPrimitives.WriteUInt32LittleEndian(_expected.AsSpan(p), color);
    }

    internal void Paint(Func<int, int, uint> pixel, bool keepAlpha = false)
    {
        for (int y = 0; y < Height; y++)
            for (int x = 0; x < Width; x++)
                Set(x, y, pixel(x, y), keepAlpha);
    }

    internal void VerifyGuards()
    {
        for (int i = 0; i < Bytes.Length; i++)
        {
            int y = i / Stride - Top, offset = i % Stride - Left * 4;
            if ((uint)y < Height && (uint)offset < Width * 4) continue;
            if (_expected[i] != Bytes[i])
                Assert.Fail($"Guard byte {i}, stride {Stride}, expected {_expected[i]:X2}, got {Bytes[i]:X2}");
        }
    }

    internal void Verify(string scenario = "")
    {
        VerifyGuards();
        int i = Bytes.AsSpan().CommonPrefixLength(_expected);
        if (i == Bytes.Length) return;
        int y = i / Stride - Top, offset = i % Stride - Left * 4;
        Assert.Fail($"{scenario} pixel ({offset / 4},{y}), channel {offset % 4}, byte {i}, stride {Stride}, expected {_expected[i]:X2}, got {Bytes[i]:X2}");
    }
}

internal static class Samples
{
    internal static uint Bgra(int b, int g, int r, int a = 255) =>
        (uint)(Math.Clamp(b, 0, 255) | Math.Clamp(g, 0, 255) << 8 |
               Math.Clamp(r, 0, 255) << 16 | a << 24);

    internal static byte Sample(int x, int y, int channel) => y switch
    {
        0 => 0,
        1 => 255,
        2 => (byte)(x * 71 + channel * 89 + 11),
        3 => (byte)((x + channel) % 2 == 0 ? 127 : 128),
        _ => (byte)((x + channel) % 2 == 0 ? 1 : 254)
    };

    internal static byte[] Plane(int width, int height, int channel) =>
        Enumerable.Range(0, width * height).Select(i => Sample(i % width, i / width, channel)).ToArray();

    internal static byte[] Write(Action<BinaryWriter> emit)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        emit(writer);
        return stream.ToArray();
    }

    internal static void Words(this BinaryWriter writer, params ReadOnlySpan<int> values)
    {
        foreach (int value in values)
            writer.Write(checked((ushort)value));
    }

    internal static byte[] Block(ushort kind, byte[] body) => Write(w =>
    {
        w.Write(kind);
        w.Write(body.Length + 6);
        w.Write(body);
    });

    internal static byte[] NsPacket(int loss, bool subsampled, byte[] y, byte[] co, byte[] cg, byte[] a) =>
        Write(w =>
        {
            w.Write(y.Length);
            w.Write(co.Length);
            w.Write(cg.Length);
            w.Write(a.Length);
            w.Write((byte)loss);
            w.Write(subsampled);
            w.Words(0);
            w.Write(y);
            w.Write(co);
            w.Write(cg);
            w.Write(a);
        });
}

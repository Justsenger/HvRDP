using System.Numerics;
using HvRDP.Channels;
using static HvRDP.Tests.MultiplexingGfx.Check;
using static HvRDP.Tests.MultiplexingGfx.ZgfxBits;

namespace HvRDP.Tests.MultiplexingGfx;

// Only the token families used by the fixtures. Bits are appended most significant first.
internal sealed class ZgfxBits
{
    private readonly List<byte> _bytes = [ZgfxDecompressor.DescriptorSingle, 0x20];
    private int _used;

    internal void Put(int value, int width)
    {
        for (int i = width - 1; i >= 0; i--)
        {
            if (_used == 0) _bytes.Add(0);
            _bytes[^1] |= (byte)(((value >> i) & 1) << (7 - _used));
            _used = (_used + 1) & 7;
        }
    }

    internal void Copy(int distance, int count)
    {
        switch (distance)
        {
            case >= 1 and <= 31:
                Put(0b10001, 5);
                Put(distance, 5);
                break;
            case >= 54944 and < 317088:
                Put(0b1011100, 7);
                Put(distance - 54944, 18);
                break;
            case >= 2414240 and <= 2500001:
                Put(0b10111101, 8);
                Put(distance - 2414240, 21);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(distance));
        }
        if (count == 3)
        {
            Put(0, 1);
            return;
        }
        int width = BitOperations.Log2((uint)count);
        Put(-1, width - 1);
        Put(0, 1);
        Put(count - (1 << width), width);
    }

    internal byte[] Finish(bool ones = false)
    {
        byte unused = (byte)((8 - _used) & 7);
        if (ones) _bytes[^1] |= (byte)((1 << unused) - 1);
        return [.. _bytes, unused];
    }

    internal static byte[] Match(int distance, int count)
    {
        var bits = new ZgfxBits();
        bits.Copy(distance, count);
        return bits.Finish();
    }

    internal static byte[] Literals(ReadOnlySpan<byte> data, bool ones = false)
    {
        var bits = new ZgfxBits();
        foreach (byte b in data) bits.Put(b, 9);
        return bits.Finish(ones);
    }

    internal static byte[] Raw(ReadOnlySpan<byte> data) => [ZgfxDecompressor.DescriptorSingle, 0, .. data];

    internal static byte[] Multi(int total, params byte[][] singles)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write(ZgfxDecompressor.DescriptorMultipart);
        writer.Write(checked((ushort)singles.Length));
        writer.Write(total);
        foreach (var single in singles)
        {
            writer.Write(single.Length - 1);
            writer.Write(single, 1, single.Length - 1);
        }
        return stream.ToArray();
    }
}

[TestClass]
public sealed class ZgfxTests
{
    private const int Segment = 65536;
    private const int Ring = 2_500_000;
    private readonly ZgfxDecompressor _decoder = new();

    private void Decodes(byte[] packet, ReadOnlySpan<byte> expected)
    {
        Assert.IsTrue(_decoder.TryDecompress(packet, out var output));
        Assert.AreEqual(expected.Length, output.Length);
        Assert.IsTrue(output.SequenceEqual(expected), "Output differs from the independent byte sequence.");
    }

    private void Fails(byte[] packet)
    {
        Assert.IsFalse(_decoder.TryDecompress(packet, out var output));
        Assert.IsTrue(output.IsEmpty);
    }

    [TestMethod]
    public void RandomTokenSequencesMatchScalarHistoryAcrossWrapAndRawAlignment()
    {
        var random = new Random(1708);
        var seed = new byte[Ring - 8];
        random.NextBytes(seed);
        Decodes(Raw(seed), seed);
        var history = new List<byte>(seed);
        for (int pass = 0; pass < 120; pass++)
        {
            int start = history.Count;
            var bits = new ZgfxBits();
            int prefix = pass % 8;
            for (int i = 0; i < prefix; i++)
            {
                byte b = (byte)random.Next(256);
                history.Add(b);
                bits.Put(b, 9);
            }
            bits.Put(17, 5);
            bits.Put(0, 5);
            bits.Put(9, 15);
            bits.Put(0, (8 - ((prefix * 9 + 25) & 7)) & 7);
            for (int i = 0; i < 9; i++)
            {
                byte b = (byte)random.Next(256);
                history.Add(b);
                bits.Put(b, 8);
            }
            for (int i = 0; i < 64; i++)
            {
                if (random.Next(4) == 0)
                {
                    byte b = (byte)random.Next(256);
                    history.Add(b);
                    bits.Put(b, 9);
                    continue;
                }
                int distance = i % 7 == 0 ? Ring - random.Next(32) : random.Next(1, 32);
                int count = random.Next(3, 80);
                bits.Copy(distance, count);
                for (int j = 0; j < count; j++) history.Add(history[^distance]);
            }
            Decodes(bits.Finish(pass % 2 == 0), System.Runtime.InteropServices.CollectionsMarshal.AsSpan(history)[start..]);
        }
    }

    [TestMethod]
    public void MissingPrefixesAndTruncatedCodesCannotBorrowPaddingBits()
    {
        for (int suffix = 0; suffix < 16; suffix++)
        {
            var invalid = new ZgfxBits();
            invalid.Put(0b10000, 5);
            invalid.Put(suffix, 4);
            Fails(invalid.Finish());
        }
        foreach (int value in new[] { 0, 1, 77, 255 })
        for (int used = 1; used < 9; used++)
        {
            var cut = new ZgfxBits();
            cut.Put(value >> (9 - used), used);
            Fails(cut.Finish(ones: true));
        }
        var missing = new ZgfxBits();
        missing.Put(383, 9);
        Fails(missing.Finish());
        Fails([0xE0, 0x20, 0x00, 9]);
    }

    [TestMethod]
    [DataRow(65535)]
    [DataRow(65536)]
    [DataRow(65537)]
    public void LiteralOutputAtSingleSegmentBoundary(int count)
    {
        byte[] expected = Pattern(count);
        byte[] packet = Literals(expected);
        if (count > Segment) Fails(packet);
        else Decodes(packet, expected);
    }

    [TestMethod]
    [DataRow(65535)]
    [DataRow(65536)]
    [DataRow(65537)]
    public void SplitLiteralStreamSupportsLongBackReference(int count)
    {
        byte[] expected = Pattern(count);
        Decodes(Multi(count, Literals(expected.AsSpan(0, 65534)), Literals(expected.AsSpan(65534))), expected);
        if (count < Segment) Fails(Match(Segment, 3));
        else Decodes(Match(Segment, Segment), expected.AsSpan(count - Segment));
    }

    [TestMethod]
    [DataRow(3)]
    [DataRow(4)]
    [DataRow(7)]
    [DataRow(8)]
    [DataRow(32767)]
    [DataRow(32768)]
    [DataRow(65535)]
    [DataRow(65536)]
    [DataRow(65537)]
    public void DistanceOneExpandsAcrossLengthCodeTransitions(int count)
    {
        Decodes(Raw([0xA7]), [0xA7]);
        if (count > Segment) Fails(Match(1, count));
        else Decodes(Match(1, count), Enumerable.Repeat((byte)0xA7, count).ToArray());
    }

    [TestMethod]
    [DataRow(65535, 65535)]
    [DataRow(65536, 65536)]
    [DataRow(65537, 65537)]
    [DataRow(2499999, 2499999)]
    [DataRow(2500000, 2500000)]
    [DataRow(2500001, 2500000)]
    public void OldestAvailableSequenceSurvivesRawHistoryWrite(int written, int distance)
    {
        byte[] history = Pattern(written);
        Decodes(Raw(history), history);
        var expected = new byte[Segment];
        for (int i = 0; i < expected.Length; i++)
            expected[i] = history[written - distance + i % distance];
        Decodes(Match(distance, Segment), expected);
    }

    [TestMethod]
    [DataRow(0, 1)]
    [DataRow(2, 3)]
    [DataRow(65535, 65536)]
    [DataRow(65536, 65537)]
    [DataRow(2499999, 2500000)]
    [DataRow(2500001, 2500001)]
    public void DistanceCannotExceedInitializedHistory(int written, int distance)
    {
        var seed = Pattern(written);
        Decodes(Raw(seed), seed);
        Fails(Match(distance, 3));
    }

    [TestMethod]
    [DataRow(1)]
    [DataRow(2)]
    [DataRow(8)]
    public void LiteralWritesAndOverlappingMatchesStraddlePhysicalRing(int bytesToEnd)
    {
        var initial = Pattern(Ring - bytesToEnd);
        Decodes(Raw(initial), initial);
        byte[] suffix = [0x10, 0x20, 0x30, 0x40, 0x50];
        Decodes(Literals(suffix), suffix);
        var repeated = new byte[Segment];
        for (int i = 0; i < Segment; i++) repeated[i] = suffix[i % suffix.Length];
        Decodes(Match(5, Segment), repeated);
        Decodes(Match(Segment, Segment), repeated);
        int oldest = suffix.Length + 2 * Segment - bytesToEnd;
        Decodes(Match(Ring, 17), initial.AsSpan(oldest, 17));
    }

    [TestMethod]
    public void ResetDropsBothWrittenBytesAndTheValidDistance()
    {
        Decodes(Raw([1, 2, 3]), [1, 2, 3]);
        Decodes(Match(3, 3), [1, 2, 3]);
        _decoder.Reset();
        Fails(Match(1, 3));
        Decodes(Literals([7]), [7]);
        Fails(Match(2, 3));
        Decodes(Match(1, 3), [7, 7, 7]);
    }

    [TestMethod]
    [DataRow(1)]
    [DataRow(2)]
    [DataRow(3)]
    [DataRow(4)]
    [DataRow(5)]
    [DataRow(6)]
    [DataRow(7)]
    public void AllOnesPaddingIsIgnoredOnlyWhenMarkedUnused(int unused)
    {
        byte[] expected = Pattern(8 - unused);
        byte[] packet = Literals(expected, ones: true);
        int mask = (1 << unused) - 1;
        Assert.AreEqual(mask, packet[^2] & mask);
        Assert.AreEqual((byte)unused, packet[^1]);
        Decodes(packet, expected);
        packet[^1] = 0;
        Fails(packet);
    }

    [TestMethod]
    public void AlignedRunBetweenTwoLiteralsFeedsTheNextMatch()
    {
        var bits = new ZgfxBits();
        bits.Put(0x91, 9);
        bits.Put(0b10001, 5);
        bits.Put(0, 5);
        bits.Put(3, 15);
        bits.Put(0x3F, 6);
        bits.Put(0x123456, 24);
        bits.Put(0xAB, 9);
        bits.Copy(4, 4);
        Decodes(bits.Finish(true), [0x91, 0x12, 0x34, 0x56, 0xAB, 0x12, 0x34, 0x56, 0xAB]);
    }

    [TestMethod]
    [DataRow(65535)]
    [DataRow(65536)]
    [DataRow(65537)]
    public void RawMultipartHasAPerSegmentLimit(int length)
    {
        var bytes = Pattern(length);
        byte[] packet = Multi(length, Raw(bytes));
        if (length > Segment) Fails(packet);
        else Decodes(packet, bytes);
    }

    [TestMethod]
    [DataRow(5)]
    [DataRow(7)]
    public void MultipartMustExactlyFillDeclaredOutput(int total) =>
        Fails(Multi(total, Raw([1, 2, 3]), Match(3, 3)));

    [TestMethod]
    public void CompressedSecondSegmentUsesTheFirstBeforeConcatenation() =>
        Decodes(Multi(7, Raw([1, 2, 3]), Match(3, 4)), [1, 2, 3, 1, 2, 3, 1]);

    [TestMethod, DoNotParallelize]
    [DataRow(-1)]
    [DataRow(0)]
    [DataRow(1)]
    public void MultipartQuotaWithCompleteSegmentBodies(int delta)
    {
        int total = HvRdpLimits.MaxZgfxOutputBytes + delta;
        List<byte[]> segments = [];
        for (int i = 0; i < total / Segment; i++)
        {
            var bits = new ZgfxBits();
            bits.Put((byte)i, 9);
            bits.Copy(1, Segment - 1);
            segments.Add(bits.Finish());
        }
        int tail = total % Segment;
        if (tail != 0) segments.Add(Raw(new byte[tail]));
        byte[] packet = Multi(total, segments.ToArray());
        if (delta > 0)
        {
            Fails(packet);
            Fails(Match(1, 3));
            return;
        }
        Assert.IsTrue(_decoder.TryDecompress(packet, out var result));
        Assert.AreEqual(total, result.Length);
        for (int i = 0; i < total / Segment; i++)
            Assert.IsFalse(result.Slice(i * Segment, Segment).ContainsAnyExcept((byte)i), $"Segment {i}");
        Assert.IsFalse(result[^tail..].ContainsAnyExcept((byte)0));
    }
}

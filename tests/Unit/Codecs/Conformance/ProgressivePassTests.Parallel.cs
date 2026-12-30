using System.Buffers.Binary;
using System.Security.Cryptography;
using HvRDP.Codecs;

namespace HvRDP.Tests.CodecsConformance;

public sealed partial class ProgressivePassTests
{
    private const int GridWidth = 256, GridHeight = 128;

    internal static byte[] Grid(int gray, bool delta = false, bool simple = false, bool duplicate = false,
        bool refine = false, bool upgrade = false, bool corrupt = false)
    {
        var tiles = new byte[8][];
        for (int i = 0; i < tiles.Length; i++)
        {
            int index = duplicate && i == 7 ? 0 : i;
            byte[] block;
            if (upgrade)
            {
                block = Upgrade(0, [0, 0, 0, 0], new byte[12]);
                BinaryPrimitives.WriteUInt16LittleEndian(block.AsSpan(9), (ushort)(index % 4));
                BinaryPrimitives.WriteUInt16LittleEndian(block.AsSpan(11), (ushort)(index / 4));
            }
            else
            {
                short[] samples = new short[4096];
                samples[4032] = (short)(gray - 128 + i);
                block = First(samples, refine ? 1 : 0, index % 4, index / 4, delta);
                if (simple)
                {
                    block = [.. block.AsSpan(0, 14), .. block.AsSpan(15)];
                    block[0] = 0xC5;
                    BinaryPrimitives.WriteInt32LittleEndian(block.AsSpan(2), block.Length);
                }
            }
            if (corrupt && i == 5) block[6] = 2;
            tiles[i] = block;
        }
        return Frame(false, refine ? 1 : 0, tiles, [new(0, 0, GridWidth, GridHeight)]);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void ParallelAndSerialHaveIdenticalHistoryAndPixels(bool alpha)
    {
        using var parallel = new ProgressiveDecoder();
        using var serial = new ProgressiveDecoder { ForceSerial = true };
        var a = new byte[GridWidth * GridHeight * 4];
        new Random(681).NextBytes(a);
        var b = a.ToArray();
        var ra = new Region16();
        var rb = new Region16();
        uint id = 0;
        void Compare(byte[] packet, uint context, bool success = true, bool fanOut = true)
        {
            var before = SHA256.HashData(a);
            id++;
            bool Run(ProgressiveDecoder d, byte[] pixels, Region16 r) =>
                d.TryDecompress(1, id, packet, pixels, GridWidth * 4, alpha, GridWidth, GridHeight, 0, 0, r, context);
            Assert.AreEqual(success, Run(parallel, a, ra));
            Assert.AreEqual(success, Run(serial, b, rb));
            Assert.AreEqual(fanOut, parallel.UsedParallelWorkers);
            Assert.IsFalse(serial.UsedParallelWorkers);
            Assert.IsTrue(ra.Rectangles.SequenceEqual(rb.Rectangles));
            CollectionAssert.AreEqual(SHA256.HashData(b), SHA256.HashData(a));
            if (!success)
            {
                CollectionAssert.AreEqual(before, SHA256.HashData(a));
                Assert.IsTrue(ra.IsEmpty);
            }
        }

        Compare(Grid(129, refine: true), 1);
        Compare(Grid(142, simple: true), 2);
        Compare(Grid(0, upgrade: true), 1);
        Compare(Grid(133, delta: true), 3);
        Compare(Grid(153, corrupt: true), 1, success: false);
        Compare([.. Grid(170), 0xCC], 1, success: false);
        Compare(Grid(130, delta: true), 2);
        Assert.AreEqual((byte)137, a[0]);
        Compare(Grid(130, delta: true, duplicate: true), 2, fanOut: false);
        Assert.AreEqual((byte)148, a[0]);
        Assert.AreEqual(3, parallel.ContextCount);
        Assert.AreEqual(Math.Clamp(Environment.ProcessorCount / 2, 2, 4) - 1, parallel.LiveWorkers);
        parallel.Dispose();
        Assert.AreEqual(0, parallel.LiveWorkers);
        Assert.IsFalse(parallel.TryDecompress(1, id, Grid(150), a, GridWidth * 4, alpha,
            GridWidth, GridHeight, 0, 0, ra));
    }

    [TestMethod]
    public void InvalidationCancelsUncommittedGridAndProviderJoinsIdleWorkers()
    {
        using var provider = new GfxSoftwareCodecProvider();
        var d = provider.Progressive;
        byte[] pixels = new byte[GridWidth * GridHeight * 4];
        var invalid = new Region16();
        foreach (Action cancel in new Action[] { () => provider.DeleteEncodingContext(1, 3),
            () => provider.DeleteSurfaceContext(1), () => provider.ResetCodecs(false), provider.Dispose })
        {
            Assert.IsTrue(d.Prepare(1, 7, Grid(155), pixels.Length, GridWidth * 4, GridWidth, GridHeight, 0, 0, 3));
            Assert.IsGreaterThan(0, d.LiveWorkers);
            cancel();
            Assert.IsFalse(d.Commit(pixels, false, invalid));
            Assert.IsFalse(pixels.AsSpan().ContainsAnyExcept((byte)0));
            Assert.AreEqual(0, d.ContextCount);
        }
        Assert.AreEqual(0, d.LiveWorkers);
    }

    [TestMethod]
    public void WarmParallelBatchesAllocateNoPerTileOrPerFrameObjects()
    {
        using var d = new ProgressiveDecoder();
        var input = Grid(130);
        byte[] pixels = new byte[GridWidth * GridHeight * 4];
        var invalid = new Region16();
        bool Run(uint id) => d.TryDecompress(1, id, input, pixels, GridWidth * 4, false,
            GridWidth, GridHeight, 0, 0, invalid);
        for (uint i = 0; i < 8; i++) Assert.IsTrue(Run(i));
        long before = GC.GetAllocatedBytesForCurrentThread();
        bool valid = true;
        for (uint i = 8; i < 40; i++) valid &= Run(i);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.IsTrue(valid);
        Assert.AreEqual(0L, allocated);
    }
}

using System.Diagnostics;
using System.Runtime.InteropServices;
using HvRDP.Graphics;
using HvRDP.Memory;
using HvRDP.Tests.GpuMemory;
using static HvRDP.Tests.GpuMemory.Inspect;

namespace HvRDP.Tests.HardwareVideo;

[TestClass, DoNotParallelize, TestCategory("HardwareVideo"), TestCategory("HardwareGpu")]
internal sealed class HardwareVideoMatrixTests : TrackResources
{
    [TestMethod]
    [DataRow(64, 64, 64, 64)]
    [DataRow(1680, 1050, 1680, 1056)]
    [DataRow(1680, 1050, 1728, 1088)]
    [DataRow(1920, 1080, 1920, 1088)]
    [DataRow(1921, 1081, 1936, 1088)]
    [DataRow(1921, 1081, 1984, 1088)]
    public void AvcCodedPaddingNeverReplacesVisibleEdges(int w, int h, int codedW, int codedH)
    {
        // Bright padding, a distinct one-pixel border and a dark interior expose
        // row-pitch, off-by-one and visible-versus-coded dimension mistakes.
        byte Luma(int x, int y) => x >= w || y >= h ? (byte)235
            : x == 0 || y == 0 || x == w - 1 || y == h - 1 ? (byte)176 : (byte)64;
        byte[] picture = AvcPicture(codedW, codedH, Luma);
        using var cpu = new FrameCompositor();
        using var gfx = new GfxSurfacePipeline(cpu, static () => { }, static _ => { });
        Assert.IsTrue(gfx.CanDecodeH264);
        Map(gfx, w, h);
        gfx.StartFrame(1, 1);
        gfx.WireToSurfaceAvc420(1, [new(0, 0, codedW, codedH)], picture);
        gfx.EndFrame(1, 2);
        using var frame = cpu.ProduceNextFrame();
        Assert.IsNotNull(frame);
        Assert.AreEqual((w, h, w * h * 4), (frame.Width, frame.Height, frame.ByteLength));
        Assert.AreEqual(new HvRdpRect(0, 0, w, h), frame.DamageBounds);
        var surface = Read<SurfaceStore>(gfx, "_store").FindSurfaceLocked(1)!;
        Assert.IsGreaterThanOrEqualTo((uint)codedW, surface.MainNv12.Width);
        Assert.IsGreaterThanOrEqualTo((uint)codedH, surface.MainNv12.Height);
        var pixels = frame.Pixels;
        for (int y = 0; y < h; y++)
        for (int x = 0; x < w; x++)
        {
            int offset = y * frame.Stride + x * 4;
            int green = pixels[offset + 1];
            bool edge = Luma(x, y) == 176;
            if (pixels[offset + 3] != 255 || !(edge ? green is >= 160 and <= 210 : green is >= 35 and <= 90))
                Assert.Fail($"Unexpected luma at ({x},{y}): G={green}, edge={edge}");
        }
    }

    [TestMethod]
    [DataRow(64, 64)]
    [DataRow(65, 63)]
    [DataRow(127, 64)]
    [DataRow(128, 63)]
    [DataRow(65, 65)]
    [DataRow(127, 127)]
    [DataRow(193, 129)]
    public void HevcLastPartialCtuIsClippedToOddSurface(int w, int h)
    {
        using var cpu = new FrameCompositor();
        using var gfx = new GfxSurfacePipeline(cpu, static () => { }, static _ => { });
        Assert.IsTrue(gfx.CanDecodeHevc);
        Map(gfx, w, h);
        int codedW = (w + 63) & ~63, codedH = (h + 63) & ~63;
        int columns = codedW / 64;
        bool IsRed(int tile) => codedH == 64 ? columns > 1 : (tile / columns + tile % columns) % 2 == 0;
        ReadOnlySpan<byte> picture = codedH > 64 ? HevcPicture(codedW == 256, IsRed)
            : codedW > 64 ? NativeVideoTests.WideRed() : NativeVideoTests.HevcBlue();
        gfx.StartFrame(1, 1);
        gfx.WireToSurfaceHevc420(1, [new(0, 0, codedW, codedH)], picture);
        gfx.EndFrame(1, 2);
        using var frame = cpu.ProduceNextFrame();
        Assert.IsNotNull(frame);
        Assert.AreEqual((w, h, w * h * 4), (frame.Width, frame.Height, frame.ByteLength));
        Assert.AreEqual(new HvRdpRect(0, 0, w, h), frame.DamageBounds);
        for (int y = 0; y < h; y++)
        for (int x = 0; x < w; x++)
        {
            int offset = y * frame.Stride + x * 4;
            bool red = IsRed(y / 64 * columns + x / 64);
            var pixel = frame.Pixels.Slice(offset, 4);
            if (pixel[red ? 2 : 0] <= 180 || pixel[red ? 0 : 2] >= 95 || pixel[3] != 255)
                Assert.Fail($"Unexpected CTU colour at ({x},{y}): BGRA={Convert.ToHexString(pixel)}");
        }
    }

    [TestMethod]
    public void SixtyPipelinesReleaseFramesDevicesAndHandlesAfterReset()
    {
        using var process = Process.GetCurrentProcess();
        for (int i = 0; i < 10; i++) ExercisePipeline(i);
        process.Refresh();
        _ = process.HandleCount;
        _ = process.PrivateMemorySize64;

        // Equal-size batches, identical GC points. Check product ownership before GC.
        long[] handles = new long[7], memory = new long[7];
        for (int batch = 0; batch <= 6; batch++)
        {
            if (batch > 0)
                for (int i = 0; i < 10; i++) ExercisePipeline((batch - 1) * 10 + i);

            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true);
            process.Refresh();
            handles[batch] = process.HandleCount;
            memory[batch] = process.PrivateMemorySize64;
        }

        CheckGrowth("handles", handles, 8);
        CheckGrowth("private bytes", memory, 32L * 1024 * 1024);
    }

    private static void CheckGrowth(string metric, long[] samples, long limit)
    {
        string detail = $"{metric} at 0..60 step 10: {string.Join(", ", samples)}";
        Console.WriteLine(detail);
        Assert.IsLessThanOrEqualTo(limit, samples[^1] - samples[0], detail);
        Assert.IsFalse(samples.Zip(samples.Skip(1), (a, b) => b > a).All(growing => growing), detail);
    }

    private static void ExercisePipeline(int round)
    {
        const int width = 321, height = 201;
        byte blue = (byte)(round + 20);
        using (var cpu = new FrameCompositor())
        {
            var gfx = new GfxSurfacePipeline(cpu, static () => { }, static _ => { });
            using (gfx)
            {
                Assert.IsTrue(gfx.IsHardwareD3D11);
                using var subscription = gfx.SubscribeGpuFrames(static () => { }, out var reader);
                Map(gfx, width, height);
                Paint(gfx, blue, bounds: new(0, 0, width, height));
                Assert.IsGreaterThan(0, Volatile.Read(ref SharedTexturePool.LiveSlots));
                using var gpu = reader.TakeLatest();
                Assert.IsNotNull(gpu);
                Assert.IsFalse(gpu.TextureHandle.IsInvalid);
                using var witness = new HandleWitness(gpu.TextureHandle.DangerousGetHandle());
                Assert.AreEqual((width, height, gfx.AdapterLuid), (gpu.Width, gpu.Height, gpu.AdapterLuid));
                Assert.IsTrue(gfx.SyncGpuToCpuIfNeeded(11));
                using var frame = cpu.CaptureLatestFrame();
                Assert.IsNotNull(frame);
                Assert.AreEqual((width, height), (frame.Width, frame.Height));
                var pixels = MemoryMarshal.Cast<byte, uint>(frame.Pixels);
                Assert.IsFalse(pixels.ContainsAnyExcept(0xFF2D1700u | blue));
                gfx.ResetConnection();
                Assert.IsNull(reader.TakeLatest());
                Assert.IsFalse(gfx.SyncGpuToCpuIfNeeded(12));
                Assert.IsFalse(gpu.TextureHandle.IsClosed);
                Pixel(frame, width - 1, height - 1, blue);
                gpu.Dispose();
                Assert.IsTrue(gpu.TextureHandle.IsClosed);
                witness.AssertClosed();
            }
            Assert.AreEqual(0u, gfx.DeviceRefsAfterRelease);
        }
        Assert.AreEqual(0, Volatile.Read(ref SharedTexturePool.LiveSlots));
        Assert.AreEqual(0L, Interlocked.Read(ref FrameLeasePool.ActiveLeases));
        Assert.AreEqual(0L, FrameLeasePool.ActiveUnmanagedAllocations);
        Assert.AreEqual(0L, FrameLeasePool.TotalAllocatedUnmanagedBytes);
    }

    // One IDR slice per macroblock row. Use I_PCM at transitions and horizontal
    // prediction elsewhere. The test luma and neutral chroma never require escaping.
    internal static byte[] AvcPicture(int width, int height, Func<int, int, byte> luma)
    {
        static string ExpGolomb(int value)
        {
            string bits = Convert.ToString(value + 1, 2);
            return bits.PadLeft(bits.Length * 2 - 1, '0');
        }

        int columns = width / 16, rows = height / 16;
        var bytes = new List<byte>(rows * 1024) { 0, 0, 0, 1, 0x67, 0x42, 0xc0, 0x2a };
        int bit = 0;
        void Bits(string bits)
        {
            foreach (char digit in bits)
            {
                if (bit == 0) bytes.Add(0);
                if (digit == '1') bytes[^1] |= (byte)(128 >> bit);
                bit = (bit + 1) % 8;
            }
        }

        Bits("110110100" + ExpGolomb(columns - 1) + ExpGolomb(rows - 1) + "11001");
        bit = 0;
        bytes.AddRange([0, 0, 0, 1, 0x68, 0xce, 0x3c, 0x80]);
        var samples = new byte[384];
        samples.AsSpan(256).Fill(128);
        for (int top = 0; top < height; top += 16)
        {
            bytes.AddRange([0, 0, 0, 1, 0x65]);
            Bits(ExpGolomb(top / 16 * columns) + "011100001001010");
            bool previousPcm = false;
            for (int left = 0; left < width; left += 16)
            {
                bool horizontal = left != 0;
                for (int y = 0; y < 16; y++)
                {
                    byte prediction = samples[y * 16 + 15];
                    for (int x = 0; x < 16; x++)
                    {
                        byte value = luma(left + x, top + y);
                        samples[y * 16 + x] = value;
                        horizontal &= value == prediction;
                    }
                }
                if (horizontal)
                {
                    // I16x16 horizontal, no residuals. An I_PCM neighbour gives nC=16.
                    Bits(previousPcm ? "01111000011" : "011111");
                }
                else
                {
                    Bits("000011010");
                    bit = 0;
                    bytes.AddRange(samples);
                }
                previousPcm = !horizontal;
            }
            Bits("1");
            bit = 0;
        }
        return bytes.ToArray();
    }

    // Extend NativeVideoTests.WideRed to a grid of independent single-CTU slices.
    // SPS width/height are re-encoded for each grid. Use the red/blue 64x64
    // entropy payloads from D3D11AndRdpgfxPipelineTests, with no trailing AUD.
    internal static byte[] HevcPicture(bool wide, Func<int, bool> isRed)
    {
        var bytes = new List<byte>(400);
        bytes.AddRange(Convert.FromHexString(
            "000000014601100000000140010C01FFFF0408000003009FA800000300003CBA0240" +
            "000000014201010408000003009FA800000300003C" +
            (wide ? "A008080C165BA924CAF0168080000003008000000F04" : "A0102020596EA4932BC05A020000030002000003003C10") +
            "000000014401C172B02240"));
        byte[] red = Convert.FromHexString("EB0201FFCF95FFDA4FA5E11DD45479C0");
        byte[] blue = Convert.FromHexString("EB0201858C7E8392D0FF7CA55151E7");
        int count = wide ? 12 : 4;
        for (int tile = 0; tile < count; tile++)
        {
            bytes.AddRange([0, 0, 1, 0x28, 1]);
            if (tile == 0)
                bytes.AddRange([0xaf, 0x78]);
            else
            {
                // First flag cleared, then the two- or four-bit slice address
                // after the PPS id, followed by the original ten bits and byte alignment.
                int addressBits = wide ? 4 : 2;
                int header = ((1 << addressBits | tile) << 10) | 0x1ef;
                int padding = wide ? 7 : 1;
                header <<= padding;
                if (wide) bytes.Add((byte)(header >> 16));
                bytes.Add((byte)(header >> 8));
                bytes.Add((byte)header);
            }
            bytes.AddRange(isRed(tile) ? red : blue);
        }
        return bytes.ToArray();
    }
}

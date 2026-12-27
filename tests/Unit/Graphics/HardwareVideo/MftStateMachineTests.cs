using System.Diagnostics;
using HvRDP.Graphics;
using HvRDP.Memory;
using HvRDP.Tests.GpuMemory;
using static HvRDP.Tests.GpuMemory.Inspect;

[assembly: DiscoverInternals]

namespace HvRDP.Tests.HardwareVideo;

[TestClass, DoNotParallelize, TestCategory("HardwareVideo"), TestCategory("HardwareGpu")]
internal sealed class MftStateMachineTests : TrackResources
{
    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(false, true)]
    [DataRow(true, true)]
    public async Task EveryAccessUnitProducesItsOwnPictureBeforeNextInput(bool hevc, bool resize)
    {
        // Use one MTA and one decoder across both changes. No synthetic output or final drain.
        await Task.Run(() => DecodeSequence(hevc, resize)).WaitAsync(TimeSpan.FromSeconds(30));
    }

    private static void DecodeSequence(bool hevc, bool resize)
    {
        using var cpu = new FrameCompositor();
        using var gfx = new GfxSurfacePipeline(cpu, static () => { }, static _ => { });
        Assert.IsTrue(gfx.IsHardwareD3D11);
        Assert.IsTrue(hevc ? gfx.CanDecodeHevc : gfx.CanDecodeH264, $"Missing {(hevc ? "HEVC" : "H.264")} MFT");
        Map(gfx, resize ? 256 : 128, resize ? 192 : 128);
        var surface = Read<SurfaceStore>(gfx, "_store").FindSurfaceLocked(1)!;
        DxgiVideoMftDecoder? first = null;
        long sequence = 0;
        nint transform = 0;
        int count = resize ? 12 : 4;
        for (int i = 0; i < count; i++)
        {
            bool wide = i is >= 4 and < 8;
            int width = wide ? 256 : 128, height = wide ? 192 : 128;
            int marker = i + 1;
            string step = $"{(hevc ? "HEVC" : "AVC")} AU {marker} ({width}x{height})";
            var area = new HvRdpRect(0, 0, width, height);
            gfx.StartFrame((uint)marker, (uint)marker);
            if (hevc)
                gfx.WireToSurfaceHevc420(1, [area],
                    HardwareVideoMatrixTests.HevcPicture(wide, tile => IsSet(marker, tile)));
            else
                gfx.WireToSurfaceAvc420(1, [area], AvcPicture(wide, marker));
            gfx.EndFrame((uint)marker, (ulong)marker + 1);

            var decoder = hevc ? surface.HevcDecoder : surface.MainDecoder;
            Assert.IsNotNull(decoder, step);
            nint mft = PointerValue(decoder, "_mft");
            Assert.AreNotEqual(nint.Zero, mft, step);
            if (first == null)
            {
                first = decoder;
                transform = mft;
                Console.WriteLine($"{step} ProcessOutput: {OutputModule(mft)}, adapter={gfx.AdapterLuid:X16}");
            }

            Assert.AreSame(first, decoder, step);
            Assert.AreEqual(transform, mft, step);
            ulong outputs = Read<ulong>(decoder, "_outputCount");
            Console.WriteLine($"{step} copied={outputs}, pts={Read<ulong>(decoder, "_ptsCounter")}");
            Assert.AreEqual((ulong)marker, outputs, step);
            Assert.AreEqual((uint)width, Read<uint>(decoder, "_outWidth"), step);
            Assert.AreEqual((uint)height, Read<uint>(decoder, "_outHeight"), step);
            using var picture = cpu.ProduceNextFrame();
            Assert.IsNotNull(picture, step);
            Assert.IsGreaterThan(sequence, picture.Sequence, step);
            sequence = picture.Sequence;
            Assert.AreEqual(surface.Width, picture.Width);
            Assert.AreEqual(surface.Height, picture.Height);
            for (int tile = 0; tile < width * height / 4096; tile++)
            {
                int x = tile % (width / 64) * 64 + 32;
                int y = tile / (width / 64) * 64 + 32;
                int offset = y * picture.Stride + x * 4;
                var pixel = picture.Pixels.Slice(offset, 4);
                bool on = IsSet(marker, tile);
                bool correct = hevc
                    ? (on ? pixel[2] > 180 && pixel[0] < 95 : pixel[0] > 190 && pixel[2] < 95)
                    : (on ? pixel[1] > 160 : pixel[1] is > 20 and < 95);
                Assert.IsTrue(correct && pixel[3] == 255,
                    $"{step} tile {tile}, expected bit {on}, BGRA={Convert.ToHexString(pixel)}");
            }
        }
        gfx.Dispose();
        Assert.AreEqual(0u, gfx.DeviceRefsAfterRelease);
    }

    // Resolve the transform's actual ProcessOutput entry, not just a DLL loaded during probing.
    private static unsafe string OutputModule(nint mft)
    {
        nint entry = (*(nint**)mft)[25];
        using var process = Process.GetCurrentProcess();
        foreach (ProcessModule module in process.Modules)
        {
            if ((nuint)(entry - module.BaseAddress) < (nuint)module.ModuleMemorySize)
                return $"{module.ModuleName} {module.FileVersionInfo.FileVersion}";
        }
        throw new AssertFailedException("No module owns the active IMFTransform.ProcessOutput entry.");
    }

    // Four binary tiles uniquely identify each submission, including the first after a resize.
    private static bool IsSet(int marker, int tile) => (marker & (1 << (tile % 4))) != 0;

    private static byte[] AvcPicture(bool wide, int marker)
    {
        int width = wide ? 256 : 128;
        return HardwareVideoMatrixTests.AvcPicture(width, wide ? 192 : 128,
            (x, y) => IsSet(marker, y / 64 * (width / 64) + x / 64) ? (byte)190 : (byte)60);
    }
}

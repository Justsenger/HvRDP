using System.Runtime.CompilerServices;
using HvRDP.Graphics;
using HvRDP.Memory;
using static HvRDP.Tests.GpuMemory.Inspect;

namespace HvRDP.Tests.GpuMemory;

[TestClass, DoNotParallelize, TestCategory("HardwareGpu")]
public sealed class NativeVideoTests : TrackResources
{
    // Use the same small IDR vectors as the repository's existing pipeline tests.
    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "get_HevcIdr1")]
    internal static extern ReadOnlySpan<byte> HevcBlue(D3D11AndRdpgfxPipelineTests? owner = null);

    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "get_HevcIdr2")]
    private static extern ReadOnlySpan<byte> HevcRed(D3D11AndRdpgfxPipelineTests? owner = null);

    private static void WithPipeline(Action<GfxSurfacePipeline, FrameCompositor> check)
    {
        using var cpu = new FrameCompositor();
        using var pipeline = new GfxSurfacePipeline(cpu, () => { }, _ => { });
        Assert.IsTrue(pipeline.IsHardwareD3D11);
        check(pipeline, cpu);
        pipeline.Dispose();
        Assert.AreEqual(0u, pipeline.DeviceRefsAfterRelease, "Unreleased device after decoding");
    }

    // Adapt the 1080p I_PCM fixture in D3D11AndRdpgfxPipelineTests.Invariants.
    // Give the coded padding rows a different luma from the visible bottom band.
    private static byte[] Picture(byte top, byte bottom, byte padding)
    {
        var data = new List<byte>(36000)
        {
            0,0,0,1,0x67,0x42,0xC0,0x28,0xDA,0x01,0xE0,0x08,0x9F,0x95,
            0,0,0,1,0x68,0xCE,0x3C,0x80
        };
        var samples = new byte[384];
        samples.AsSpan(0, 128).Fill(top);
        samples.AsSpan(128, 128).Fill(bottom);
        samples.AsSpan(256).Fill(128);
        for (int row = 0; row < 68; row++)
        {
            data.AddRange([0, 0, 0, 1, 0x65]);
            string address = Convert.ToString(120 * row + 1, 2);
            string bits = address.PadLeft(address.Length * 2 - 1, '0') + "011100001001010000011010";
            bits = bits.PadRight((bits.Length + 7) & ~7, '0');
            for (int i = 0; i < bits.Length; i += 8)
                data.Add(Convert.ToByte(bits.Substring(i, 8), 2));
            if (row == 67) samples.AsSpan(128, 128).Fill(padding);
            data.AddRange(samples);
            data.AddRange([0x26, 0x19]);
            for (int col = 2; col < 119; col++) data.Add(0x39);
            data.Add(0x3C);
        }
        return data.ToArray();
    }

    [TestMethod]
    [DataRow("420", false)]
    [DataRow("444v1", false)]
    [DataRow("444v2", false)]
    [DataRow("444v1", true)]
    [DataRow("444v2", true)]
    public Task CroppedMainPlaneStopsAt1080AndPreservesOutsideDamage(string codec, bool auxiliary) =>
        Task.Run(() => WithPipeline((gfx, cpu) =>
        {
            Assert.IsTrue(gfx.CanDecodeH264);
            Map(gfx, 1920, 1080);
            gfx.SolidFill(1, 11, 23, 45, [new(0, 0, 1920, 1080)]);
            gfx.EndFrame(1, 2);
            using var before = cpu.ProduceNextFrame();
            Assert.IsNotNull(before);
            var main = Picture(80, 160, 235);
            var damage = new HvRdpRect(1, 1056, 15, 1088);
            if (codec == "420")
                gfx.WireToSurfaceAvc420(1, [damage], main);
            else
                gfx.WireToSurfaceAvc444(1, codec == "444v2", 0, [damage], main, [damage],
                    auxiliary ? Picture(128, 128, 128) : []);
            gfx.EndFrame(2, 3);
            using var decoded = cpu.ProduceNextFrame();
            Assert.IsNotNull(decoded);
            Assert.AreEqual(1920 * 1080 * 4, decoded.ByteLength);
            Assert.AreEqual(new HvRdpRect(1, 1056, 15, 1080), decoded.DamageBounds);
            Pixel(decoded, 0, 1079, 11);
            Pixel(decoded, 15, 1079, 11);
            Pixel(decoded, 3, 1055, 11);
            Pixel(before, 3, 1079, 11);
            byte Luma(int y) => decoded.Pixels[y * decoded.Stride + 3 * 4 + 1];
            Assert.IsGreaterThan((byte)50, Luma(1079));
            Assert.IsLessThan((byte)110, Luma(1079));
            Assert.IsGreaterThan((byte)135, Luma(1071));
            Assert.AreEqual(Luma(1063), Luma(1079));
            var surface = Read<SurfaceStore>(gfx, "_store").FindSurfaceLocked(1)!;
            Assert.IsGreaterThanOrEqualTo(1080u, surface.MainNv12.Height);
            Assert.IsNotNull(surface.MainDecoder);
            Assert.IsNull(surface.AuxDecoder);
            Assert.AreEqual(auxiliary, surface.AuxNv12.Width != 0);
        })).WaitAsync(TimeSpan.FromSeconds(8));

    [TestMethod]
    [DataRow("420", "0000010910")]
    [DataRow("420", "000000016742C0")]
    [DataRow("420", "00000168")]
    [DataRow("444v1", "000000010910")]
    [DataRow("444v2", "00000167")]
    [DataRow("444v1-aux", "00000141")]
    [DataRow("444v2-aux", "00000165")]
    public Task IncompleteNalCannotPublishStaleOrUninitializedPixels(string codec, string bytes) =>
        Task.Run(() => WithPipeline((gfx, cpu) =>
        {
            Assert.IsTrue(gfx.CanDecodeH264);
            Map(gfx, 64, 64);
            HvRdpRect full = new(0, 0, 64, 64);
            var fragment = Convert.FromHexString(bytes);
            bool aux = codec.EndsWith("-aux", StringComparison.Ordinal);
            try
            {
                if (codec == "420") gfx.WireToSurfaceAvc420(1, [full], fragment);
                else gfx.WireToSurfaceAvc444(1, codec.Contains("v2", StringComparison.Ordinal),
                    aux ? (byte)2 : (byte)0, [full], fragment, [], []);
            }
            catch (HvRdpProtocolException ex)
            {
                Assert.AreEqual(HvRdpErrorCode.CodecError, ex.ErrorCode);
                Assert.IsInstanceOfType<DxgiVideoMftDecoder.VideoDecodeFailure>(ex.InnerException);
            }
            var surface = Read<SurfaceStore>(gfx, "_store").FindSurfaceLocked(1)!;
            var decoder = surface.MainDecoder;
            Assert.IsNotNull(decoder);
            Assert.AreEqual(0UL, Read<ulong>(decoder, "_outputCount"));
            Assert.IsFalse(surface.HasContent);
            Assert.AreEqual(0u, surface.MainNv12.Width + surface.AuxNv12.Width);
            gfx.EndFrame(1, 2);
            Assert.IsNull(cpu.CaptureLatestFrame());
        })).WaitAsync(TimeSpan.FromSeconds(8));

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public Task NativeHevcHandlesConsecutiveAccessUnitsWithOrWithoutSecondAud(bool withAud) =>
        Task.Run(() => WithPipeline((gfx, cpu) =>
        {
            Assert.IsTrue(gfx.CanDecodeHevc, "HEVC hardware transform unavailable.");
            Map(gfx, 64, 64);
            HvRdpRect full = new(0, 0, 64, 64);
            gfx.WireToSurfaceHevc420(1, [full], HevcBlue());
            gfx.EndFrame(1, 2);
            using var first = cpu.ProduceNextFrame();
            Assert.IsNotNull(first);
            gfx.WireToSurfaceHevc420(1, [full], HevcRed()[(withAud ? 0 : 7)..]);
            gfx.EndFrame(2, 3);
            using var second = cpu.ProduceNextFrame();
            Assert.IsNotNull(second);
            int middle = first.Stride * 32 + 128;
            Assert.IsGreaterThan((byte)190, first.Pixels[middle]);
            Assert.IsLessThan((byte)95, second.Pixels[middle]);
            Assert.IsGreaterThan((byte)180, second.Pixels[middle + 2]);
            Assert.AreEqual(first.Sequence + 1, second.Sequence);
        })).WaitAsync(TimeSpan.FromSeconds(8));

    // Red IDR derived from HevcIdr2. The SPS codes width 128, and the
    // second independent slice addresses the right-hand 64x64 coding unit.
    internal static byte[] WideRed() => Convert.FromHexString(
        "000000014601100000000140010C01FFFF0408000003009FA800000300001EBA02400000" +
        "00014201010408000003009FA800000300001EA010204165BA924CAF0168080000030008" +
        "00000300F040000000014401C172B022400000012801AF78EB0201FFCF95FFDA4FA5E11D" +
        "D45479C0000001280137BCEB0201FFCF95FFDA4FA5E11DD45479C0");

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public Task HevcSpsChangeReconfiguresSameDecoderAndPreservesUnpaintedArea(bool grow) =>
        Task.Run(() => WithPipeline((gfx, cpu) =>
        {
            Assert.IsTrue(gfx.CanDecodeHevc);
            Map(gfx, 128, 64);
            HvRdpRect left = new(0, 0, 64, 64);
            HvRdpRect full = new(0, 0, 128, 64);
            var surface = Read<SurfaceStore>(gfx, "_store").FindSurfaceLocked(1)!;
            for (int i = 0; i < 2; i++)
            {
                bool wide = grow == (i == 1);
                var previous = surface.HevcDecoder;
                gfx.WireToSurfaceHevc420(1, [wide ? full : left], wide ? WideRed() : HevcBlue());
                gfx.EndFrame((uint)i, (ulong)i + 2);
                Assert.IsNotNull(surface.HevcDecoder);
                if (previous != null) Assert.AreSame(previous, surface.HevcDecoder);
                Assert.AreEqual(wide ? 128u : 64u, Read<uint>(surface.HevcDecoder, "_outWidth"));
                Assert.AreEqual(64u, Read<uint>(surface.HevcDecoder, "_outHeight"));
                using var frame = cpu.ProduceNextFrame();
                Assert.IsNotNull(frame);
                int row = 32 * frame.Stride;
                Assert.IsGreaterThan((byte)180, frame.Pixels[row + 32 * 4 + (wide ? 2 : 0)]);
                if (wide || i == 1)
                    Assert.IsGreaterThan((byte)180, frame.Pixels[row + 100 * 4 + 2]);
                else Pixel(frame, 100, 32, 0, 0, 0);
            }
        })).WaitAsync(TimeSpan.FromSeconds(8));

    [TestMethod]
    [DataRow(64, 64)]
    [DataRow(1920, 1088)]
    [DataRow(1280, 720)]
    public unsafe void Nv12ReusesMatchingViewsThenReplacesBothPlanes(int width, int height)
    {
        WithPipeline((gfx, _) =>
        {
            var backend = Read<D3D11Backend>(gfx, "_backend");
            Nv12GpuTexture tex = default;
            try
            {
                Assert.IsTrue(tex.Ensure(backend.Device, (uint)width, (uint)height));
                var old = tex;
                Assert.IsTrue(tex.Ensure(backend.Device, (uint)width, (uint)height));
                Assert.IsTrue(old.Texture == tex.Texture && tex.SrvY == old.SrvY && tex.SrvUV == old.SrvUV);
                Assert.IsTrue(tex.Ensure(backend.Device, (uint)width + 16, (uint)height + 16));
                Assert.IsTrue(tex.SrvY != null && tex.SrvUV != null && tex.SrvY != tex.SrvUV);
                D3D11ComInterop.Texture2D_GetDesc(tex.Texture, out var desc);
                Assert.AreEqual((uint)width + 16, desc.Width);
                Assert.AreEqual((uint)height + 16, desc.Height);
                Assert.AreEqual(D3D11ComInterop.DXGI_FORMAT_NV12, desc.Format);
            }
            finally
            {
                tex.Dispose();
                tex.Dispose();
            }
            Assert.AreEqual(0u, tex.Width | tex.Height);
            Assert.IsTrue(tex.Texture == null && tex.SrvY == null && tex.SrvUV == null);
        });
    }
}

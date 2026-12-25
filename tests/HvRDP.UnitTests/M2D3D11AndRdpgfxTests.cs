using System.Buffers.Binary;
using System.Runtime.InteropServices;
using HvRDP.Channels;
using HvRDP.Graphics.D3D11;
using HvRDP.Memory;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static HvRDP.Graphics.D3D11.D3D11ComInterop;

namespace HvRDP.UnitTests;

[TestClass]
public sealed unsafe partial class M2D3D11AndRdpgfxTests
{
    private const int CO_E_NOTINITIALIZED = unchecked((int)0x800401F0);

    [LibraryImport("ole32.dll", EntryPoint = "CoGetApartmentType")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int CoGetApartmentType(out int pAptType, out int pAptQualifier);

    internal static ReadOnlySpan<byte> H264Idr1 =>
    [
        0x00,0x00,0x00,0x01,0x67,0x42,0xC0,0x0D,0x95,0xB1,0x09,0xA1,0x00,0x00,0x03,0x00,0x01,0x00,0x00,0x03,0x00,0x3C,0x0D,0xA0,0x88,0x46,0xE0,
        0x00,0x00,0x00,0x01,0x68,0xCA,0x8F,0x20,0x00,0x00,0x00,0x01,0x09,0x10,0x00,0x00,0x00,0x01,0x67,0x42,0xC0,0x0D,0x95,0xB1,0x09,0xA1,
        0x00,0x00,0x03,0x00,0x01,0x00,0x00,0x03,0x00,0x3C,0x0D,0xA0,0x88,0x46,0xE0,0x00,0x00,0x00,0x01,0x68,0xCA,0x8F,0x20,0x00,0x00,0x00,0x01,
        0x06,0x05,0x2F,0x02,0xF8,0x61,0x50,0xFC,0x70,0x41,0x72,0xB7,0x32,0x48,0xF3,0xA7,0x2A,0x3D,0x34,0x4D,0x69,0x63,0x72,0x6F,0x73,0x6F,0x66,0x74,
        0x20,0x48,0x2E,0x32,0x36,0x34,0x20,0x45,0x6E,0x63,0x6F,0x64,0x65,0x72,0x20,0x56,0x31,0x2E,0x35,0x2E,0x33,0x00,0x80,0x00,0x00,0x00,0x01,
        0x06,0x05,0xE8,0xCB,0xB2,0x13,0x92,0x98,0x73,0x43,0xDA,0xA8,0xA6,0xC7,0x42,0x98,0x35,0x6C,0xF5,0x73,0x72,0x63,0x3A,0x33,0x20,0x68,0x3A,0x36,
        0x34,0x20,0x77,0x3A,0x36,0x34,0x20,0x66,0x70,0x73,0x3A,0x33,0x30,0x2E,0x30,0x30,0x30,0x20,0x70,0x66,0x3A,0x36,0x36,0x20,0x6C,0x76,0x6C,0x3A,
        0x34,0x20,0x62,0x3A,0x30,0x20,0x62,0x71,0x70,0x3A,0x33,0x20,0x67,0x6F,0x70,0x3A,0x39,0x30,0x20,0x69,0x64,0x72,0x3A,0x39,0x30,0x20,0x73,0x6C,
        0x63,0x3A,0x31,0x20,0x63,0x6D,0x70,0x3A,0x30,0x20,0x72,0x63,0x3A,0x31,0x20,0x71,0x70,0x3A,0x32,0x36,0x20,0x72,0x61,0x74,0x65,0x3A,0x35,0x30,
        0x30,0x30,0x30,0x30,0x20,0x70,0x65,0x61,0x6B,0x3A,0x30,0x20,0x62,0x75,0x66,0x66,0x3A,0x31,0x38,0x37,0x35,0x30,0x30,0x20,0x72,0x65,0x66,0x3A,
        0x32,0x20,0x73,0x72,0x63,0x68,0x3A,0x33,0x32,0x20,0x61,0x73,0x72,0x63,0x68,0x3A,0x31,0x20,0x73,0x75,0x62,0x70,0x3A,0x31,0x20,0x70,0x61,0x72,
        0x3A,0x36,0x20,0x33,0x20,0x33,0x20,0x72,0x6E,0x64,0x3A,0x30,0x20,0x63,0x61,0x62,0x61,0x63,0x3A,0x30,0x20,0x6C,0x70,0x3A,0x32,0x20,0x63,0x74,
        0x6E,0x74,0x3A,0x30,0x20,0x61,0x75,0x64,0x3A,0x31,0x20,0x6C,0x61,0x74,0x3A,0x30,0x20,0x77,0x72,0x6B,0x3A,0x31,0x32,0x20,0x76,0x75,0x69,0x3A,
        0x31,0x20,0x6C,0x79,0x72,0x3A,0x31,0x20,0x3C,0x3C,0x00,0x80,0x00,0x00,0x00,0x01,0x65,0x88,0x80,0x4B,0xFF,0xFF,0xF0,0x45,0x14,0x00,0x0F,0x78,
        0xE0,0x00,0x20,0x6D,0x1C,0x00,0x04,0x0C,0xEF,0xBE,0xFA,0xEB,0xAE,0xBA,0xEB,0xAE,0xBA,0xEB,0xAE,0xBC,
    ];

    private static ReadOnlySpan<byte> H264Idr2 =>
    [
        0x00,0x00,0x00,0x01,0x67,0x42,0xC0,0x0D,0x95,0xB1,0x09,0xA1,0x00,0x00,0x03,0x00,0x01,0x00,0x00,0x03,0x00,0x3C,0x0D,0xA0,0x88,0x46,0xE0,
        0x00,0x00,0x00,0x01,0x68,0xCA,0x8F,0x20,0x00,0x00,0x00,0x01,0x09,0x10,0x00,0x00,0x00,0x01,0x67,0x42,0xC0,0x0D,0x95,0xB1,0x09,0xA1,
        0x00,0x00,0x03,0x00,0x01,0x00,0x00,0x03,0x00,0x3C,0x0D,0xA0,0x88,0x46,0xE0,0x00,0x00,0x00,0x01,0x68,0xCA,0x8F,0x20,0x00,0x00,0x00,0x01,
        0x06,0x05,0x2F,0x02,0xF8,0x61,0x50,0xFC,0x70,0x41,0x72,0xB7,0x32,0x48,0xF3,0xA7,0x2A,0x3D,0x34,0x4D,0x69,0x63,0x72,0x6F,0x73,0x6F,0x66,0x74,
        0x20,0x48,0x2E,0x32,0x36,0x34,0x20,0x45,0x6E,0x63,0x6F,0x64,0x65,0x72,0x20,0x56,0x31,0x2E,0x35,0x2E,0x33,0x00,0x80,0x00,0x00,0x00,0x01,
        0x06,0x05,0xE8,0xCB,0xB2,0x13,0x92,0x98,0x73,0x43,0xDA,0xA8,0xA6,0xC7,0x42,0x98,0x35,0x6C,0xF5,0x73,0x72,0x63,0x3A,0x33,0x20,0x68,0x3A,0x36,
        0x34,0x20,0x77,0x3A,0x36,0x34,0x20,0x66,0x70,0x73,0x3A,0x33,0x30,0x2E,0x30,0x30,0x30,0x20,0x70,0x66,0x3A,0x36,0x36,0x20,0x6C,0x76,0x6C,0x3A,
        0x34,0x20,0x62,0x3A,0x30,0x20,0x62,0x71,0x70,0x3A,0x33,0x20,0x67,0x6F,0x70,0x3A,0x39,0x30,0x20,0x69,0x64,0x72,0x3A,0x39,0x30,0x20,0x73,0x6C,
        0x63,0x3A,0x31,0x20,0x63,0x6D,0x70,0x3A,0x30,0x20,0x72,0x63,0x3A,0x31,0x20,0x71,0x70,0x3A,0x32,0x36,0x20,0x72,0x61,0x74,0x65,0x3A,0x35,0x30,
        0x30,0x30,0x30,0x30,0x20,0x70,0x65,0x61,0x6B,0x3A,0x30,0x20,0x62,0x75,0x66,0x66,0x3A,0x31,0x38,0x37,0x35,0x30,0x30,0x20,0x72,0x65,0x66,0x3A,
        0x32,0x20,0x73,0x72,0x63,0x68,0x3A,0x33,0x32,0x20,0x61,0x73,0x72,0x63,0x68,0x3A,0x31,0x20,0x73,0x75,0x62,0x70,0x3A,0x31,0x20,0x70,0x61,0x72,
        0x3A,0x36,0x20,0x33,0x20,0x33,0x20,0x72,0x6E,0x64,0x3A,0x30,0x20,0x63,0x61,0x62,0x61,0x63,0x3A,0x30,0x20,0x6C,0x70,0x3A,0x32,0x20,0x63,0x74,
        0x6E,0x74,0x3A,0x30,0x20,0x61,0x75,0x64,0x3A,0x31,0x20,0x6C,0x61,0x74,0x3A,0x30,0x20,0x77,0x72,0x6B,0x3A,0x31,0x32,0x20,0x76,0x75,0x69,0x3A,
        0x31,0x20,0x6C,0x79,0x72,0x3A,0x31,0x20,0x3C,0x3C,0x00,0x80,0x00,0x00,0x00,0x01,0x65,0x88,0x80,0x4B,0xFF,0xFF,0xF0,0x45,0x14,0x3E,0x38,0x00,
        0x08,0x0C,0xC7,0x00,0x01,0x04,0x2B,0xDD,0xF7,0xD6,0xEB,0xAE,0xBA,0xEB,0xAE,0xBA,0xEB,0xAE,0xBC,
    ];

    private static ReadOnlySpan<byte> HevcIdr1 =>
    [
        0x00,0x00,0x00,0x01,0x46,0x01,0x10,0x00,0x00,0x00,0x01,0x40,0x01,0x0C,0x01,0xFF,0xFF,0x04,0x08,0x00,0x00,0x03,
        0x00,0x9F,0xA8,0x00,0x00,0x03,0x00,0x00,0x1E,0xBA,0x02,0x40,0x00,0x00,0x00,0x01,0x42,0x01,0x01,0x04,0x08,0x00,
        0x00,0x03,0x00,0x9F,0xA8,0x00,0x00,0x03,0x00,0x00,0x1E,0xA0,0x20,0x81,0x05,0x96,0xEA,0x49,0x32,0xBC,0x05,0xA0,
        0x20,0x00,0x00,0x03,0x00,0x20,0x00,0x00,0x03,0x03,0xC1,0x00,0x00,0x00,0x01,0x44,0x01,0xC1,0x72,0xB0,0x22,0x40,
        0x00,0x00,0x01,0x28,0x01,0xAF,0x78,0xEB,0x02,0x01,0x85,0x8C,0x7E,0x83,0x92,0xD0,0xFF,0x7C,0xA5,0x51,0x51,0xE7,
    ];

    private static ReadOnlySpan<byte> HevcIdr2 =>
    [
        0x00,0x00,0x00,0x01,0x46,0x01,0x10,0x00,0x00,0x00,0x01,0x40,0x01,0x0C,0x01,0xFF,0xFF,0x04,0x08,0x00,0x00,0x03,
        0x00,0x9F,0xA8,0x00,0x00,0x03,0x00,0x00,0x1E,0xBA,0x02,0x40,0x00,0x00,0x00,0x01,0x42,0x01,0x01,0x04,0x08,0x00,
        0x00,0x03,0x00,0x9F,0xA8,0x00,0x00,0x03,0x00,0x00,0x1E,0xA0,0x20,0x81,0x05,0x96,0xEA,0x49,0x32,0xBC,0x05,0xA0,
        0x20,0x00,0x00,0x03,0x00,0x20,0x00,0x00,0x03,0x03,0xC1,0x00,0x00,0x00,0x01,0x44,0x01,0xC1,0x72,0xB0,0x22,0x40,
        0x00,0x00,0x01,0x28,0x01,0xAF,0x78,0xEB,0x02,0x01,0xFF,0xCF,0x95,0xFF,0xDA,0x4F,0xA5,0xE1,0x1D,0xD4,0x54,0x79,
        0xC0,
    ];

    [TestMethod]
    public void DxgiMftProbeAndPipelineInit_DoNotMutateCallerThreadStaApartment()
    {
        Exception? failure = null;
        var staThread = new Thread(() =>
        {
            try
            {
                int hrBefore = CoGetApartmentType(out int typeBefore, out int qualBefore);
                _ = DxgiVideoMftDecoder.IsH264MftAvailable();
                _ = DxgiVideoMftDecoder.IsHevcMftAvailable();

                using var compositor = new FrameCompositor();
                using var pipeline = new GfxSurfacePipeline(compositor, () => { }, _ => { });
                _ = pipeline.CanDecodeH264;
                _ = pipeline.CanDecodeHevc;

                int hrAfter = CoGetApartmentType(out int typeAfter, out int qualAfter);
                Assert.AreEqual(hrBefore, hrAfter);
                Assert.AreEqual(typeBefore, typeAfter);
                Assert.AreEqual(qualBefore, qualAfter);
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });
        staThread.SetApartmentState(ApartmentState.STA);
        staThread.Start();
        staThread.Join();

        if (failure is not null)
            throw new AssertFailedException($"STA apartment preservation failed: {failure}");
    }

    [TestMethod]
    public void D3D11Compositor_ZeroCopySharedNtHandle_CaptureFrame_RequestCpu_AndCloseDirtyFullBaseline()
    {
        using var compositor = new FrameCompositor();
        using var pipeline = new GfxSurfacePipeline(compositor, () => { }, _ => { });
        Assert.IsTrue(pipeline.IsHardwareD3D11, "Expected D3D11 hardware or WARP device on Windows host.");

        int gpuNotifications = 0;
        using IDisposable sub = pipeline.SubscribeGpuFrames(() => Interlocked.Increment(ref gpuNotifications), out IHvRdpGpuFrameReader reader);

        Assert.IsTrue(pipeline.ResetGraphics(350, 220, 100));
        Assert.IsTrue(pipeline.CreateSurface(0, 350, 220, GfxSurfacePixelFormat.Xrgb8888));
        pipeline.MapSurfaceToOutput(0, 0, 0, 100);

        pipeline.StartFrame(1, 1);
        pipeline.SolidFill(0, 0x33, 0x22, 0x11, [new HvRdpRect(10, 12, 80, 60)]);
        pipeline.SolidFill(0, 0x66, 0x55, 0x44, [new HvRdpRect(20, 20, 40, 40)]);

        // Overlapping self-copy ({10..40, 12..40} -> (20, 22) and (200, 20))
        pipeline.SurfaceToSurface(0, 0, new HvRdpRect(10, 12, 40, 40), [(20, 22), (200, 20)]);

        // Cache round-trip to (120, 100)
        Assert.IsTrue(pipeline.SurfaceToCache(0, 0xCAFEBABEUL, 7, new HvRdpRect(10, 12, 30, 32)));
        pipeline.CacheToSurface(7, 0, [(120, 100)]);
        _ = pipeline.EndFrame(1, 110);

        Assert.IsGreaterThanOrEqualTo(1, Volatile.Read(ref gpuNotifications));

        ulong initialEpoch;
        using (HvRdpGpuFrame? gf = reader.TakeLatest())
        {
            Assert.IsNotNull(gf);
            Assert.AreEqual(350, gf.Width);
            Assert.AreEqual(220, gf.Height);
            Assert.IsFalse(gf.TextureHandle.IsInvalid);
            initialEpoch = gf.Epoch;

            // Cross-device verification via ID3D11Device1::OpenSharedResource1 + IDXGIKeyedMutex
            VerifySharedGpuTexturePixels(gf);
        }

        // On-demand CPU readback (CaptureFrame equivalent) while GPU zero-copy delivery is active
        Assert.IsTrue(pipeline.SyncGpuToCpuIfNeeded(120));
        using (HvRdpFrame? cap = compositor.CaptureLatestFrame())
        {
            Assert.IsNotNull(cap);
            Assert.AreEqual(350, cap.Width);
            Assert.AreEqual(220, cap.Height);
            AssertPixelEquals(cap.Pixels, cap.Stride, 125, 105, 0x33, 0x22, 0x11, 0xFF);
        }

        // RequestCpu switches cleanly to CPU frame emission and bumps epoch
        ulong cpuEpoch = reader.RequestCpu();
        Assert.IsGreaterThan(initialEpoch, cpuEpoch);
        using (HvRdpFrame? cpuOut = compositor.ProduceNextFrame())
        {
            Assert.IsNotNull(cpuOut);
            Assert.IsTrue(cpuOut.IsFullFrame);
            Assert.AreEqual(350, cpuOut.Width);
            Assert.AreEqual(220, cpuOut.Height);
        }

        // Re-open GPU subscriber, draw GPU-only SolidFill, dispose all GPU subscribers, then draw partial fill:
        // subsequent CPU frame MUST publish a coherent full baseline containing both regions!
        sub.Dispose();
        using (IDisposable sub2 = pipeline.SubscribeGpuFrames(() => { }, out _))
        {
            pipeline.StartFrame(2, 2);
            pipeline.SolidFill(0, 0xAA, 0xBB, 0xCC, [new HvRdpRect(250, 150, 270, 170)]);
            _ = pipeline.EndFrame(2, 130);
        }

        pipeline.StartFrame(3, 3);
        pipeline.SolidFill(0, 0x10, 0x20, 0x30, [new HvRdpRect(0, 0, 8, 8)]);
        _ = pipeline.EndFrame(3, 140);

        using (HvRdpFrame? afterClose = compositor.ProduceNextFrame())
        {
            Assert.IsNotNull(afterClose);
            Assert.IsTrue(afterClose.IsFullFrame);
            AssertPixelEquals(afterClose.Pixels, afterClose.Stride, 260, 160, 0xAA, 0xBB, 0xCC, 0xFF);
            AssertPixelEquals(afterClose.Pixels, afterClose.Stride, 4, 4, 0x10, 0x20, 0x30, 0xFF);
        }
    }

    [TestMethod]
    public void DxgiMft_Real64x64_Avc420_And_Avc444v2_DecodeAndShaderConvertWithZeroLag()
    {
        uint codecMask = 0;
        using var compositor = new FrameCompositor();
        using var pipeline = new GfxSurfacePipeline(compositor, () => { }, bit => codecMask |= bit);
        if (!pipeline.CanDecodeH264)
            return;

        using IDisposable sub = pipeline.SubscribeGpuFrames(() => { }, out IHvRdpGpuFrameReader reader);
        Assert.IsTrue(pipeline.ResetGraphics(64, 64, 200));
        Assert.IsTrue(pipeline.CreateSurface(0, 64, 64, GfxSurfacePixelFormat.Xrgb8888));
        pipeline.MapSurfaceToOutput(0, 0, 0, 200);

        HvRdpRect full64 = new(0, 0, 64, 64);

        // Frame 1: AVC420 64x64 IDR
        pipeline.StartFrame(1, 1);
        pipeline.WireToSurfaceAvc420(0, [full64], H264Idr1);
        _ = pipeline.EndFrame(1, 210);

        Assert.AreNotEqual(0u, codecMask & RdpgfxObservedCodecBits.Avc420);
        Assert.IsTrue(pipeline.SyncGpuToCpuIfNeeded(215));
        using (HvRdpFrame? cap420 = compositor.CaptureLatestFrame())
        {
            Assert.IsNotNull(cap420);
            int off = 32 * cap420.Stride + 32 * 4;
            Assert.IsGreaterThan((byte)210, cap420.Pixels[off + 0]); // B
            Assert.IsGreaterThan((byte)165, cap420.Pixels[off + 1]); // G
            Assert.IsLessThan((byte)110, cap420.Pixels[off + 2]);    // R
            Assert.AreEqual((byte)255, cap420.Pixels[off + 3]);      // A
        }

        // Frame 2: AVC444v2 LC=0 dual stream (main + aux chroma)
        pipeline.StartFrame(2, 2);
        pipeline.WireToSurfaceAvc444(0, isV2: true, lc: 0, [full64], H264Idr1, [full64], H264Idr2);
        _ = pipeline.EndFrame(2, 220);

        Assert.AreNotEqual(0u, codecMask & RdpgfxObservedCodecBits.Avc444);
        using (HvRdpGpuFrame? gf444 = reader.TakeLatest())
        {
            Assert.IsNotNull(gf444);
            Assert.IsFalse(gf444.TextureHandle.IsInvalid);
        }

        Assert.IsTrue(pipeline.SyncGpuToCpuIfNeeded(225));
        using (HvRdpFrame? cap444 = compositor.CaptureLatestFrame())
        {
            Assert.IsNotNull(cap444);
            int oddColOff = 32 * cap444.Stride + 33 * 4; // Odd column receives aux chroma -> red shifted > 100
            Assert.IsGreaterThan((byte)100, cap444.Pixels[oddColOff + 2]);
            Assert.AreEqual((byte)255, cap444.Pixels[oddColOff + 3]);
        }
    }

    [TestMethod]
    public void DxgiMft_Real64x64_Hevc420_TwoFrameZeroLagDecodeWhenHostSupportsHevc()
    {
        uint codecMask = 0;
        using var compositor = new FrameCompositor();
        using var pipeline = new GfxSurfacePipeline(compositor, () => { }, bit => codecMask |= bit);
        if (!pipeline.CanDecodeHevc)
            return;

        using IDisposable sub = pipeline.SubscribeGpuFrames(() => { }, out _);
        Assert.IsTrue(pipeline.ResetGraphics(64, 64, 300));
        Assert.IsTrue(pipeline.CreateSurface(0, 64, 64, GfxSurfacePixelFormat.Xrgb8888));
        pipeline.MapSurfaceToOutput(0, 0, 0, 300);

        HvRdpRect full64 = new(0, 0, 64, 64);

        // Frame 1: Blue-dominant IDR
        pipeline.StartFrame(1, 1);
        pipeline.WireToSurfaceHevc420(0, [full64], HevcIdr1);
        _ = pipeline.EndFrame(1, 310);

        Assert.AreNotEqual(0u, codecMask & RdpgfxObservedCodecBits.Hevc420);
        Assert.IsTrue(pipeline.SyncGpuToCpuIfNeeded(315));
        using (HvRdpFrame? cap1 = compositor.CaptureLatestFrame())
        {
            Assert.IsNotNull(cap1);
            int off = 32 * cap1.Stride + 32 * 4;
            Assert.IsGreaterThan((byte)190, cap1.Pixels[off + 0]);
            Assert.IsGreaterThan((byte)140, cap1.Pixels[off + 1]);
            Assert.IsLessThan((byte)95, cap1.Pixels[off + 2]);
            Assert.AreEqual((byte)255, cap1.Pixels[off + 3]);
        }

        // Frame 2: Red-dominant IDR -> strict 0-frame lag (1-in 1-out)
        pipeline.StartFrame(2, 2);
        pipeline.WireToSurfaceHevc420(0, [full64], HevcIdr2);
        _ = pipeline.EndFrame(2, 320);

        Assert.IsTrue(pipeline.SyncGpuToCpuIfNeeded(325));
        using (HvRdpFrame? cap2 = compositor.CaptureLatestFrame())
        {
            Assert.IsNotNull(cap2);
            int off = 32 * cap2.Stride + 32 * 4;
            Assert.IsGreaterThan((byte)180, cap2.Pixels[off + 2]);
            Assert.IsLessThan((byte)105, cap2.Pixels[off + 1]);
            Assert.IsLessThan((byte)95, cap2.Pixels[off + 0]);
            Assert.AreEqual((byte)255, cap2.Pixels[off + 3]);
        }
    }

    [TestMethod]
    public void ResetGraphics_LateMap_HoldsTwoDarkFramesUntilLitWithoutRestartingOnRemap()
    {
        using var compositor = new FrameCompositor();
        using var pipeline = new GfxSurfacePipeline(compositor, () => { }, _ => { });
        int published = 0;
        using var sub = pipeline.SubscribeGpuFrames(() => published++, out _);
        void Draw(uint id, byte value, ulong now)
        {
            pipeline.StartFrame(id, id);
            pipeline.SolidFill(0, value, value, value, [new HvRdpRect(0, 0, 64, 64)]);
            _ = pipeline.EndFrame(id, now);
        }
        void Map(ulong reset, ulong mapped)
        {
            Assert.IsTrue(pipeline.ResetGraphics(64, 64, reset));
            Assert.IsTrue(pipeline.CreateSurface(0, 64, 64, GfxSurfacePixelFormat.Xrgb8888));
            pipeline.MapSurfaceToOutput(0, 0, 0, mapped);
        }

        Map(100, 100);
        Draw(1, 180, 101);
        Assert.AreEqual(1, published);
        Assert.IsTrue(pipeline.SyncGpuToCpuIfNeeded(101));

        // 26100 sign-in: 1478 ms without a mapped surface, then two dark updates.
        Map(87098, 88576);
        Draw(23, 0, 88576);
        Draw(24, 0, 88599);
        Assert.AreEqual(1, published);
        _ = pipeline.SyncGpuToCpuIfNeeded(88600);
        using var frame = compositor.CaptureLatestFrame();
        Assert.IsNotNull(frame);
        Assert.AreEqual((byte)180, frame.Pixels[0]);
        pipeline.MapSurfaceToOutput(0, 0, 0, 88602);
        Assert.AreEqual(HvRdpLimits.ResizeGateTimeoutMs - 26, pipeline.GetResizeGateWaitTimeoutMs(88602));
        Draw(25, 200, 88610);
        Assert.AreEqual(2, published);
        Assert.IsFalse(pipeline.IsResizeGateActive);

        Map(90000, 92000);
        Draw(26, 0, 92001);
        Assert.AreEqual(2, published);
        Assert.AreEqual(1, pipeline.GetResizeGateWaitTimeoutMs(92799));
        Assert.AreEqual(Timeout.Infinite, pipeline.GetResizeGateWaitTimeoutMs(92800));
        Assert.AreEqual(3, published);
    }

    [TestMethod]
    public void ResetGraphics_800msResizeGate_SuppressesBlackAndLShapeTransitionalFrames_AndFlushesOnDeadline()
    {
        using var compositor = new FrameCompositor();
        using var pipeline = new GfxSurfacePipeline(compositor, () => { }, _ => { });

        int gpuCbCount = 0;
        using IDisposable sub = pipeline.SubscribeGpuFrames(() => Interlocked.Increment(ref gpuCbCount), out _);

        HvRdpRect full64 = new(0, 0, 64, 64);

        // Initial lit frame establishes baseline sequence=1 and CPU snapshot
        Assert.IsTrue(pipeline.ResetGraphics(64, 64, 1000));
        Assert.IsTrue(pipeline.CreateSurface(0, 64, 64, GfxSurfacePixelFormat.Xrgb8888));
        pipeline.MapSurfaceToOutput(0, 0, 0, 1000);
        pipeline.StartFrame(1, 1);
        pipeline.SolidFill(0, 0xCC, 0x88, 0x44, [full64]);
        _ = pipeline.EndFrame(1, 1010);

        Assert.AreEqual(1, Volatile.Read(ref gpuCbCount));
        Assert.IsTrue(pipeline.SyncGpuToCpuIfNeeded(1010));
        using (HvRdpFrame? initCap = compositor.CaptureLatestFrame())
        {
            Assert.IsNotNull(initCap);
            Assert.AreEqual((byte)0xCC, initCap.Pixels[0]);
        }

        // Same-dimension ResetGraphics (DPI-only change) followed by transitional full-black frame -> suppressed!
        Assert.IsTrue(pipeline.ResetGraphics(64, 64, 2000));
        Assert.IsTrue(pipeline.CreateSurface(0, 64, 64, GfxSurfacePixelFormat.Xrgb8888));
        pipeline.MapSurfaceToOutput(0, 0, 0, 2000);
        pipeline.StartFrame(2, 2);
        pipeline.SolidFill(0, 0x00, 0x00, 0x00, [full64]);
        _ = pipeline.EndFrame(2, 2020);

        Assert.IsTrue(pipeline.IsResizeGateActive);
        Assert.IsTrue(pipeline.IsResizeDeferredPending);
        Assert.AreEqual(1, Volatile.Read(ref gpuCbCount));

        // L-shape transitional frame (only top-left quadrant lit, TR/BL/BR black) -> still suppressed!
        pipeline.StartFrame(3, 3);
        pipeline.SolidFill(0, 0xCC, 0x88, 0x44, [new HvRdpRect(0, 0, 28, 28)]);
        _ = pipeline.EndFrame(3, 2050);
        Assert.IsTrue(pipeline.IsResizeGateActive);
        Assert.AreEqual(1, Volatile.Read(ref gpuCbCount));

        // CaptureFrame while gated holds the previous lit frame (0xCC) instead of leaking black
        _ = pipeline.SyncGpuToCpuIfNeeded(2050);
        using (HvRdpFrame? heldCap = compositor.CaptureLatestFrame())
        {
            Assert.IsNotNull(heldCap);
            Assert.AreEqual((byte)0xCC, heldCap.Pixels[0]);
        }

        // Remaining wait before 800ms deadline
        Assert.AreEqual(HvRdpLimits.ResizeGateTimeoutMs - 100, pipeline.GetResizeGateWaitTimeoutMs(2100));
        Assert.AreEqual(1, Volatile.Read(ref gpuCbCount));

        // Real lit full frame clears gate immediately without waiting 800ms
        pipeline.StartFrame(4, 4);
        pipeline.SolidFill(0, 0xCC, 0x88, 0x44, [full64]);
        _ = pipeline.EndFrame(4, 2150);
        Assert.IsFalse(pipeline.IsResizeGateActive);
        Assert.IsFalse(pipeline.IsResizeDeferredPending);
        Assert.AreEqual(2, Volatile.Read(ref gpuCbCount));
        Assert.AreEqual(Timeout.Infinite, pipeline.GetResizeGateWaitTimeoutMs(2150));

        // Genuine dark desktop after ResetGraphics with no further EndFrame flushes at 800ms timeout
        Assert.IsTrue(pipeline.ResetGraphics(64, 64, 3000));
        Assert.IsTrue(pipeline.CreateSurface(0, 64, 64, GfxSurfacePixelFormat.Xrgb8888));
        pipeline.MapSurfaceToOutput(0, 0, 0, 3000);
        pipeline.StartFrame(5, 5);
        pipeline.SolidFill(0, 0x00, 0x00, 0x00, [full64]);
        _ = pipeline.EndFrame(5, 3010);

        Assert.AreEqual(2, Volatile.Read(ref gpuCbCount));
        Assert.AreEqual(Timeout.Infinite, pipeline.GetResizeGateWaitTimeoutMs(3000 + (ulong)HvRdpLimits.ResizeGateTimeoutMs));
        Assert.IsFalse(pipeline.IsResizeGateActive);
        Assert.AreEqual(3, Volatile.Read(ref gpuCbCount));

        Assert.IsTrue(pipeline.SyncGpuToCpuIfNeeded(3900));
        using (HvRdpFrame? darkCap = compositor.CaptureLatestFrame())
        {
            Assert.IsNotNull(darkCap);
            Assert.AreEqual((byte)0x00, darkCap.Pixels[0]);
            Assert.AreEqual((byte)0xFF, darkCap.Pixels[3]);
        }
    }

    [TestMethod]
    public void SoftwareRenderingExcludesTheFixedAvcOfferAndRetainsAdjacentProfiles()
    {
        using var compositor = new FrameCompositor();
        using var pipeline = new GfxSurfacePipeline(compositor, () => { }, _ => { }, forceSoftwareRendering: true);
        foreach (var mode in new[] { HvRdpQualityMode.Balanced, HvRdpQualityMode.Quality, HvRdpQualityMode.FrameRate })
        {
            var channel = new RdpgfxChannel(pipeline, mode, _ => { });
            byte[] wire = channel.BuildCapsAdvertisePdu(out var caps);
            Assert.AreEqual((uint)wire.Length, BinaryPrimitives.ReadUInt32LittleEndian(wire.AsSpan(4)));
            Assert.AreEqual((ushort)caps.Count, BinaryPrimitives.ReadUInt16LittleEndian(wire.AsSpan(8)));
            int pos = 10;
            foreach (var cap in caps)
            {
                Assert.AreEqual(cap.Version, BinaryPrimitives.ReadUInt32LittleEndian(wire.AsSpan(pos)));
                Assert.AreEqual(cap.DataLength, BinaryPrimitives.ReadUInt32LittleEndian(wire.AsSpan(pos+4)));
                Assert.AreEqual(cap.Flags, BinaryPrimitives.ReadUInt32LittleEndian(wire.AsSpan(pos+8)));
                if (cap.Version == RdpgfxCapVersions.V101)
                {
                    Assert.AreEqual(16u, cap.DataLength);
                    CollectionAssert.AreEqual(new byte[16], wire.AsSpan(pos+8,16).ToArray());
                }
                pos += checked(8+(int)cap.DataLength);
            }
            Assert.AreEqual(wire.Length, pos);
            Assert.AreEqual(178, wire.Length);
            Assert.HasCount(14, caps);
            Assert.IsFalse(caps.Any(c => c.Version == RdpgfxCapVersions.V101));
            {
                Assert.AreEqual(RdpgfxCapsFlags.AvcDisabled, caps.Single(c => c.Version == RdpgfxCapVersions.V100).Flags);
                Assert.AreEqual(RdpgfxCapsFlags.AvcDisabled, caps.Single(c => c.Version == RdpgfxCapVersions.V102).Flags);
                foreach (var cap in caps.Where(c => c.Version >= RdpgfxCapVersions.V100))
                    Assert.AreEqual(RdpgfxCapsFlags.AvcDisabled, cap.Flags);
            }
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void Avc444SubrectSamplesTheSameBandsAsFullSurfaceWithoutWritingNeighbours(bool isV2)
    {
        // 64×64 单张基线 IDR，16 个 I_PCM 宏块。每组 16 行的两半承载不同色度。
        List<byte> auxiliary =
        [
            0,0,0,1,0x67,0x42,0xc0,0x0a,0xda,0x10,0x99,
            0,0,0,1,0x68,0xce,0x3c,0x80,
            0,0,0,1,0x65,0xb8,0x4a,0x0d,0x00
        ];
        for (int block = 0; block < 16; block++)
        {
            if (block != 0) auxiliary.AddRange([0x0d,0x00]);
            auxiliary.AddRange(Enumerable.Repeat((byte)(70 + block),128));
            auxiliary.AddRange(Enumerable.Repeat((byte)(180 + block),128));
            auxiliary.AddRange(Enumerable.Repeat((byte)100,64));
            auxiliary.AddRange(Enumerable.Repeat((byte)140,64));
        }
        auxiliary.Add(0x80);
        HvRdpRect full = new(0,0,64,64);
        byte[] Capture(HvRdpRect? region)
        {
            using var compositor = new FrameCompositor();
            using var pipeline = new GfxSurfacePipeline(compositor, () => { }, _ => { });
            if (!pipeline.CanDecodeH264) Assert.Inconclusive("需要 H.264 硬件解码。");
            using var subscription = pipeline.SubscribeGpuFrames(() => { }, out _);
            Assert.IsTrue(pipeline.ResetGraphics(64,64,200));
            Assert.IsTrue(pipeline.CreateSurface(0,64,64,GfxSurfacePixelFormat.Xrgb8888));
            pipeline.MapSurfaceToOutput(0,0,0,200);
            pipeline.StartFrame(1,1);
            if (region is { } r)
                pipeline.WireToSurfaceAvc444(0,isV2,0,[full],H264Idr1,[r],CollectionsMarshal.AsSpan(auxiliary));
            else
                pipeline.WireToSurfaceAvc444(0,isV2,1,[full],H264Idr1,[],[]);
            _ = pipeline.EndFrame(1,210);
            Assert.IsTrue(pipeline.SyncGpuToCpuIfNeeded(215));
            using HvRdpFrame? frame = compositor.CaptureLatestFrame();
            Assert.IsNotNull(frame);
            Assert.AreEqual(256,frame.Stride);
            return frame.Pixels.ToArray();
        }
        var main = Capture(null);
        var both = Capture(full);
        Assert.IsFalse(main.AsSpan().SequenceEqual(both));
        foreach (var rect in new HvRdpRect[] { new(8,4,55,52), new(2,6,61,54), new(4,14,59,48), new(3,5,60,54) })
        {
            var partial = Capture(rect);
            for (int y = 0; y < 64; y++)
            for (int x = 0; x < 64; x++)
            {
                int offset = (y*64+x)*4;
                bool inside = x>=rect.Left && x<rect.Right && y>=rect.Top && y<rect.Bottom;
                var expected = inside ? both : main;
                if (!partial.AsSpan(offset,4).SequenceEqual(expected.AsSpan(offset,4)))
                    Assert.Fail($"局部更新的像素不一致。矩形 {rect}，位置 ({x},{y})，区域内 {inside}。");
            }
        }
    }

    [TestMethod]
    public void Avc444V1WithoutIndependentHeadersContinuesThePrimaryReferenceSequence()
    {
        ReadOnlySpan<byte> predicted = [0,0,0,1,0x41,0xe0,0,0,1,0x41,0x80];
        Assert.IsTrue(GfxSurfacePipeline.ContinuesPrimarySequence(predicted));
        Assert.IsTrue(GfxSurfacePipeline.ContinuesPrimarySequence([0,0,1,9,0x10,0,0,1,0x06,0,0,1,0x41,0x90]));
        Assert.IsFalse(GfxSurfacePipeline.ContinuesPrimarySequence(H264Idr1));
        Assert.IsFalse(GfxSurfacePipeline.ContinuesPrimarySequence([0,0,1,0x67,0x42,0,0,1,0x41,0xa0]));
        Assert.IsFalse(GfxSurfacePipeline.ContinuesPrimarySequence([0,0,1,0x68,0xaa,0,0,1,0x41,0xb0]));
        Assert.IsFalse(GfxSurfacePipeline.ContinuesPrimarySequence([0,0,1,0x65,0x90]));
        Assert.IsFalse(GfxSurfacePipeline.ContinuesPrimarySequence([0,0,1,0x41]));
        Assert.IsFalse(GfxSurfacePipeline.ContinuesPrimarySequence([0,0,3,1,0x41,0x80]));
        Assert.IsFalse(GfxSurfacePipeline.ContinuesPrimarySequence([]));
    }

    [TestMethod]
    public void RdpgfxChannel_CapNegotiation_ZgfxEnvelope_BatchPduDispatch_AndSoftwareFallback()
    {
        using var compositor = new FrameCompositor();
        using var swPipeline = new GfxSurfacePipeline(compositor, () => { }, _ => { }, forceSoftwareRendering: true);
        Assert.IsFalse(swPipeline.IsHardwareD3D11);

        uint confirmedVer = 0;
        var channel = new RdpgfxChannel(swPipeline, HvRdpQualityMode.Quality, v => confirmedVer = v);

        var outbound = new List<byte[]>();
        IDynamicChannelInstance? inst = channel.AcceptChannel(7, pdu => outbound.Add(pdu.ToArray()));
        Assert.IsNotNull(inst);
        inst.OnOpen();

        // Outbound[0] must be uncompressed RDPGFX_CAPS_ADVERTISE_PDU (cmdId = 0x0012)
        Assert.HasCount(1, outbound);
        byte[] adv = outbound[0];
        Assert.AreEqual((ushort)0x0012, BinaryPrimitives.ReadUInt16LittleEndian(adv.AsSpan(0, 2)));
        ushort capCount = BinaryPrimitives.ReadUInt16LittleEndian(adv.AsSpan(8, 2));
        Assert.AreEqual((ushort)14, capCount);

        // Verify 8.1 forces SMALL_CACHE (0x02) and 11.5 sets AVC_DISABLED | SCALEDMAP_DISABLE in Quality mode
        bool saw81 = false;
        bool saw115 = false;
        int p = 10;
        for (int i = 0; i < capCount; i++)
        {
            uint ver = BinaryPrimitives.ReadUInt32LittleEndian(adv.AsSpan(p, 4));
            uint len = BinaryPrimitives.ReadUInt32LittleEndian(adv.AsSpan(p + 4, 4));
            uint flg = BinaryPrimitives.ReadUInt32LittleEndian(adv.AsSpan(p + 8, 4));
            if (ver == RdpgfxCapVersions.V81)
            {
                saw81 = true;
                Assert.AreEqual(RdpgfxCapsFlags.SmallCache, flg);
            }
            else if (ver == RdpgfxCapVersions.V115)
            {
                saw115 = true;
                Assert.AreEqual(RdpgfxCapsFlags.AvcDisabled, flg);
            }
            p += 8 + (int)len;
        }
        Assert.IsTrue(saw81 && saw115);

        // Build a single concatenated server stream wrapped in a ZGFX uncompressed single-segment envelope (0xE0, 0x00)
        using var ms = new MemoryStream();
        ms.WriteByte(0xE0); // ZGFX_PACKET_COMPR_TYPE_RDP8 SINGLE descriptor
        ms.WriteByte(0x00); // Segment flags = uncompressed raw passthrough

        // 1. CAPS_CONFIRM (11.3 with AVC_DISABLED)
        Span<byte> confirmPdu = stackalloc byte[20];
        WriteGfxHdr(confirmPdu, 0x0013, 20);
        BinaryPrimitives.WriteUInt32LittleEndian(confirmPdu[8..12], RdpgfxCapVersions.V113);
        BinaryPrimitives.WriteUInt32LittleEndian(confirmPdu[12..16], 4u);
        BinaryPrimitives.WriteUInt32LittleEndian(confirmPdu[16..20], RdpgfxCapsFlags.AvcDisabled);
        ms.Write(confirmPdu);

        // 2. RESET_GRAPHICS (fixed 340 bytes, 64x64, 1 monitor)
        byte[] resetPdu = new byte[340];
        WriteGfxHdr(resetPdu, 0x000E, 340);
        BinaryPrimitives.WriteUInt32LittleEndian(resetPdu.AsSpan(8, 4), 64u);
        BinaryPrimitives.WriteUInt32LittleEndian(resetPdu.AsSpan(12, 4), 64u);
        BinaryPrimitives.WriteUInt32LittleEndian(resetPdu.AsSpan(16, 4), 1u);
        BinaryPrimitives.WriteInt32LittleEndian(resetPdu.AsSpan(28, 4), 64);
        BinaryPrimitives.WriteInt32LittleEndian(resetPdu.AsSpan(32, 4), 64);
        BinaryPrimitives.WriteUInt32LittleEndian(resetPdu.AsSpan(36, 4), 1u);
        ms.Write(resetPdu);

        // 3. CREATE_SURFACE (id=0, 64x64, XRGB_8888=0x20)
        Span<byte> createSurf = stackalloc byte[15];
        WriteGfxHdr(createSurf, 0x0009, 15);
        BinaryPrimitives.WriteUInt16LittleEndian(createSurf[8..10], 0);
        BinaryPrimitives.WriteUInt16LittleEndian(createSurf[10..12], 64);
        BinaryPrimitives.WriteUInt16LittleEndian(createSurf[12..14], 64);
        createSurf[14] = 0x20;
        ms.Write(createSurf);

        // 4. MAP_SURFACE_TO_OUTPUT (id=0, 0, 0)
        Span<byte> mapOut = stackalloc byte[20];
        WriteGfxHdr(mapOut, 0x000F, 20);
        ms.Write(mapOut);

        // 5. START_FRAME (frameId=42)
        Span<byte> startFrame = stackalloc byte[16];
        WriteGfxHdr(startFrame, 0x000B, 16);
        BinaryPrimitives.WriteUInt32LittleEndian(startFrame[12..16], 42u);
        ms.Write(startFrame);

        // 6. SOLID_FILL (id=0, B=0x77, G=0x88, R=0x99, rect=[0,0,64,64])
        Span<byte> solidFill = stackalloc byte[24];
        WriteGfxHdr(solidFill, 0x0004, 24);
        solidFill[10] = 0x77;
        solidFill[11] = 0x88;
        solidFill[12] = 0x99;
        solidFill[13] = 0xFF;
        BinaryPrimitives.WriteUInt16LittleEndian(solidFill[14..16], 1);
        BinaryPrimitives.WriteUInt16LittleEndian(solidFill[20..22], 64);
        BinaryPrimitives.WriteUInt16LittleEndian(solidFill[22..24], 64);
        ms.Write(solidFill);

        // 7. END_FRAME (frameId=42)
        Span<byte> endFrame = stackalloc byte[12];
        WriteGfxHdr(endFrame, 0x000C, 12);
        BinaryPrimitives.WriteUInt32LittleEndian(endFrame[8..12], 42u);
        ms.Write(endFrame);

        outbound.Clear();
        inst.OnDataReceived(ms.ToArray());

        Assert.AreEqual(RdpgfxCapVersions.V113, confirmedVer);
        // Should have emitted FRAME_ACKNOWLEDGE (0x000D) + QOE_FRAME_ACKNOWLEDGE (0x0016)
        Assert.HasCount(2, outbound);
        Assert.AreEqual((ushort)0x000D, BinaryPrimitives.ReadUInt16LittleEndian(outbound[0].AsSpan(0, 2)));
        Assert.AreEqual(42u, BinaryPrimitives.ReadUInt32LittleEndian(outbound[0].AsSpan(12, 4)));
        Assert.AreEqual((ushort)0x0016, BinaryPrimitives.ReadUInt16LittleEndian(outbound[1].AsSpan(0, 2)));

        using HvRdpFrame? frame = compositor.ProduceNextFrame();
        Assert.IsNotNull(frame);
        Assert.AreEqual(64, frame.Width);
        Assert.AreEqual(64, frame.Height);
        AssertPixelEquals(frame.Pixels, frame.Stride, 32, 32, 0x77, 0x88, 0x99, 0xFF);
    }

    private static void WriteGfxHdr(Span<byte> dst, ushort cmdId, uint length)
    {
        BinaryPrimitives.WriteUInt16LittleEndian(dst[0..2], cmdId);
        BinaryPrimitives.WriteUInt16LittleEndian(dst[2..4], 0);
        BinaryPrimitives.WriteUInt32LittleEndian(dst[4..8], length);
    }

    internal static void VerifySharedGpuTexturePixels(HvRdpGpuFrame gf, Action<ReadOnlySpan<byte>, int>? verify = null)
    {
        Span<uint> levels = [D3D_FEATURE_LEVEL_11_1, D3D_FEATURE_LEVEL_11_0, D3D_FEATURE_LEVEL_10_0];
        int hr = D3D11CreateDevice(null, D3D_DRIVER_TYPE_HARDWARE, D3D11_CREATE_DEVICE_BGRA_SUPPORT, levels, out void* cdev, out _, out void* cctx);
        if (Failed(hr))
            hr = D3D11CreateDevice(null, D3D_DRIVER_TYPE_WARP, D3D11_CREATE_DEVICE_BGRA_SUPPORT, levels, out cdev, out _, out cctx);

        Assert.IsTrue(Succeeded(hr) && cdev != null && cctx != null);
        void* dev1 = null;
        void* sharedTex = null;
        void* mutex = null;
        void* stg = null;

        try
        {
            Assert.IsTrue(Succeeded(QueryInterface(cdev, IID_ID3D11Device1, out dev1)) && dev1 != null);
            Assert.IsTrue(Succeeded(Device1_OpenSharedResource1(dev1, gf.TextureHandle.DangerousGetHandle(), IID_ID3D11Texture2D, out sharedTex)) && sharedTex != null);
            Assert.IsTrue(Succeeded(QueryInterface(sharedTex, IID_IDXGIKeyedMutex, out mutex)) && mutex != null);

            Texture2D_GetDesc(sharedTex, out D3D11_TEXTURE2D_DESC sd);
            Assert.AreEqual(DXGI_FORMAT_B8G8R8A8_UNORM, sd.Format);
            Assert.AreEqual(D3D11_RESOURCE_MISC_SHARED_NTHANDLE | D3D11_RESOURCE_MISC_SHARED_KEYEDMUTEX,
                sd.MiscFlags & (D3D11_RESOURCE_MISC_SHARED_NTHANDLE | D3D11_RESOURCE_MISC_SHARED_KEYEDMUTEX));

            Assert.AreEqual(S_OK, KeyedMutex_AcquireSync(mutex, gf.ReadKey, 1000));
            try
            {
                D3D11_TEXTURE2D_DESC stgd = sd;
                stgd.Usage = D3D11_USAGE_STAGING;
                stgd.BindFlags = 0;
                stgd.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
                stgd.MiscFlags = 0;

                Assert.IsTrue(Succeeded(Device_CreateTexture2D(cdev, in stgd, out stg)) && stg != null);
                Context_CopyResource(cctx, stg, sharedTex);
                Assert.IsTrue(Succeeded(Context_Map(cctx, stg, 0, D3D11_MAP_READ, 0, out D3D11_MAPPED_SUBRESOURCE map)));
                try
                {
                    var span = new ReadOnlySpan<byte>(map.pData, (int)(map.RowPitch * sd.Height));
                    if (verify is not null)
                    {
                        verify(span, (int)map.RowPitch);
                        return;
                    }
                    AssertPixelEquals(span, (int)map.RowPitch, 15, 15, 0x33, 0x22, 0x11, 0xFF);
                    AssertPixelEquals(span, (int)map.RowPitch, 35, 35, 0x66, 0x55, 0x44, 0xFF);
                    AssertPixelEquals(span, (int)map.RowPitch, 125, 105, 0x33, 0x22, 0x11, 0xFF);
                    AssertPixelEquals(span, (int)map.RowPitch, 215, 33, 0x66, 0x55, 0x44, 0xFF);
                }
                finally
                {
                    Context_Unmap(cctx, stg, 0);
                }
            }
            finally
            {
                _ = KeyedMutex_ReleaseSync(mutex, gf.ReturnKey);
            }
        }
        finally
        {
            SafeRelease(ref stg);
            SafeRelease(ref mutex);
            SafeRelease(ref sharedTex);
            SafeRelease(ref dev1);
            SafeRelease(ref cctx);
            SafeRelease(ref cdev);
        }
    }

    private static void AssertPixelEquals(ReadOnlySpan<byte> pixels, int stride, int x, int y, byte b, byte g, byte r, byte a)
    {
        int off = y * stride + x * 4;
        Assert.AreEqual(b, pixels[off + 0], $"B mismatch at ({x},{y})");
        Assert.AreEqual(g, pixels[off + 1], $"G mismatch at ({x},{y})");
        Assert.AreEqual(r, pixels[off + 2], $"R mismatch at ({x},{y})");
        Assert.AreEqual(a, pixels[off + 3], $"A mismatch at ({x},{y})");
    }
}

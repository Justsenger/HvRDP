using System.Runtime.InteropServices;
using HvRDP.Graphics;
using HvRDP.Memory;

namespace HvRDP.Tests;

public sealed unsafe partial class D3D11AndRdpgfxPipelineTests
{
    [TestMethod, TestCategory("HardwareGpu")]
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

    [TestMethod, TestCategory("HardwareGpu")]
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

    [TestMethod, TestCategory("HardwareGpu")]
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
}

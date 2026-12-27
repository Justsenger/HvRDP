using System.Buffers.Binary;
using HvRDP.Channels;
using HvRDP.Graphics;
using HvRDP.Memory;

namespace HvRDP.Tests;

public sealed unsafe partial class D3D11AndRdpgfxPipelineTests
{
    [TestMethod]
    public void DisplayLayoutLimitsAreAppliedToPendingImmediateAndThrottledWrites()
    {
        uint version = RdpgfxCapVersions.V101;
        bool hevc = false, fallback2k = false;
        var wire = new List<(int, int)>();
        var disp = new DispChannel(() => { }, graphicsMode: () => (version, hevc, fallback2k));
        disp.AcceptChannel(1, b => wire.Add((BitConverter.ToInt32(b[28..]), BitConverter.ToInt32(b[32..]))));
        disp.OnOpen();
        ulong now = (ulong)Environment.TickCount64;
        disp.RequestResize(3840, 2160, 100, now);
        disp.OnDataReceived([5,0,0,0, 20,0,0,0, 16,0,0,0, 0,32,0,0, 0,32,0,0]);
        Assert.AreEqual((3840, 2160), wire.Single());
        disp.RequestResize(5120, 1440, 100, now + 500);
        Assert.AreEqual((4096, 1152), wire[1]);
        version = RdpgfxCapVersions.V112;
        hevc = true;
        disp.RequestResize(5120, 1440, 100, now + 550);
        Assert.HasCount(2, wire);
        hevc = false;
        _ = disp.GetWaitTimeoutMs(now + 800);
        Assert.AreEqual((4096, 1152), wire[2]);
        disp.RequestResize(3840, 2160, 100, now + 1200);
        Assert.AreEqual((3840, 2160), wire[3]);
        hevc = true;
        disp.RequestResize(5120, 1440, 100, now + 1600);
        Assert.AreEqual((5120, 1440), wire[4]);
        Assert.AreEqual((3840, 2160), DispChannel.FitDesktop(RdpgfxCapVersions.V100, 3840, 2160, true));
        disp.RequestResize(3840, 2160, 150, now + 1650);
        Assert.AreEqual((3840, 2160, 150u), disp.GetDesktopState().Target);
        Assert.AreEqual((5120, 1440), disp.GetDesktopState().LastSent);
        fallback2k = true;
        _ = disp.GetWaitTimeoutMs(now + 1900);
        Assert.AreEqual((2560, 1440), wire[5]);
        Assert.AreEqual((2560, 1440), disp.GetDesktopState().LastSent);
        disp.RequestResize(5120, 1440, 100, now + 2200);
        Assert.AreEqual((2560, 720), wire[6]);
        var square = DispChannel.FitDesktop(version, 8192, 8192, true);
        Assert.IsTrue(square.Width == square.Height && (long)square.Width * square.Height * 4 <= HvRdpLimits.MaxFrameBufferBytes);
    }

    [TestMethod]
    public void DisplayBudgetsIncludeAlignedBoundaryAndFallbackOverridesHevc()
    {
        foreach (uint version in new uint[] { 0, RdpgfxCapVersions.V100, RdpgfxCapVersions.V101, RdpgfxCapVersions.V112 })
        {
            Assert.AreEqual((4096, 2304), DispChannel.FitDesktop(version, 4096, 2304, false));
            Assert.AreEqual((3840, 2160), DispChannel.FitDesktop(version, 3840, 2160, false));
            Assert.AreEqual((4096, 1152), DispChannel.FitDesktop(version, 5120, 1440, false));
            Assert.AreEqual((2560, 1440), DispChannel.FitDesktop(version, 3840, 2160, false, fallback2k: true));
            Assert.AreEqual((2560, 720), DispChannel.FitDesktop(version, 5120, 1440, true, fallback2k: true));
        }
        Assert.IsFalse(DispChannel.ExceedsFallbackBudget(1440, 2560));
        Assert.IsTrue(DispChannel.ExceedsFallbackBudget(800, 2561));
        Assert.IsTrue(DispChannel.ExceedsFallbackBudget(2562, 800));
        Assert.IsTrue(DispChannel.ExceedsFallbackBudget(2550, 1441));
    }

    private static void SendGraphics(IDynamicChannelInstance channel, ushort command, byte[] body)
    {
        byte[] pdu = new byte[10 + body.Length];
        pdu[0] = 0xE0;
        WriteGfxHdr(pdu.AsSpan(2), command, (uint)(8 + body.Length));
        body.CopyTo(pdu, 10);
        channel.OnDataReceived(pdu);
    }

    private static IDynamicChannelInstance ConfirmGraphics(GfxSurfacePipeline pipeline, uint version)
    {
        uint selected = 0;
        var gfx = new RdpgfxChannel(pipeline, HvRdpQualityMode.Quality, v => selected = v);
        _ = gfx.BuildCapsAdvertisePdu(out var offers);
        foreach (uint v in new uint[] { 0xA0502, 0xA0600, 0xA0601, 0xA0701, 0xB0101, 0xB0200, 0xB0300 })
            Assert.AreEqual(RdpgfxCapsFlags.AvcDisabled, offers.Single(c => c.Version == v).Flags);
        var channel = gfx.AcceptChannel(7, _ => { });
        Assert.IsNotNull(channel);
        channel.OnOpen();
        var body = new byte[12];
        BinaryPrimitives.WriteUInt32LittleEndian(body, version);
        body[4] = 4;
        body[8] = (byte)RdpgfxCapsFlags.AvcDisabled;
        SendGraphics(channel, 0x13, body);
        Assert.AreEqual(version, selected);
        return channel;
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void ScaledMappingsMatchOnCpu(bool window) => VerifyScaledMappingsMatch(gpu: false, window);

    [TestMethod, TestCategory("HardwareGpu")]
    [DataRow(false)]
    [DataRow(true)]
    public void ScaledMappingsMatchOnSharedTextureAndCapture(bool window) => VerifyScaledMappingsMatch(gpu: true, window);

    private static void VerifyScaledMappingsMatch(bool gpu, bool window)
    {
        using var compositor = new FrameCompositor();
        using var pipeline = new GfxSurfacePipeline(compositor, () => { }, _ => { }, forceSoftwareRendering: !gpu);
        var channel = ConfirmGraphics(pipeline, window ? 0xA0600u : 0xA0502u);
        IHvRdpGpuFrameReader? reader = null;
        using var sub = gpu ? pipeline.SubscribeGpuFrames(() => { }, out reader) : null;
        Assert.IsTrue(pipeline.ResetGraphics(9, 6, 10));
        Assert.IsTrue(pipeline.CreateSurface(3, window ? 4 : 2, 2, GfxSurfacePixelFormat.Xrgb8888));
        if (window)
            SendGraphics(channel, 0x18, [3,0, 5,0,0,0,1,0,0,0, 2,0,0,0, 2,0,0,0, 6,0,0,0, 4,0,0,0]);
        else
            SendGraphics(channel, 0x17, [3,0,0,0, 2,0,0,0, 1,0,0,0, 6,0,0,0, 4,0,0,0]);

        pipeline.StartFrame(1, 1);
        pipeline.SolidFill(3, 12, 34, 56, [new HvRdpRect(0, 0, 2, 2)]);
        pipeline.SolidFill(3, 90, 87, 65, [new HvRdpRect(1, 1, 2, 2)]);
        _ = pipeline.EndFrame(1, 20);
        void Verify(ReadOnlySpan<byte> pixels, int stride)
        {
            int x = window ? 0 : 2, y = window ? 0 : 1;
            if (!window)
                AssertPixelEquals(pixels, stride, 1, 1, 0, 0, 0, 255);
            AssertPixelEquals(pixels, stride, x, y, 12, 34, 56, 255);
            AssertPixelEquals(pixels, stride, x + 2, y + 3, 12, 34, 56, 255);
            AssertPixelEquals(pixels, stride, x + 3, y + 2, 90, 87, 65, 255);
            AssertPixelEquals(pixels, stride, x + 5, y + 3, 90, 87, 65, 255);
        }
        if (gpu)
        {
            using var texture = reader!.TakeLatest();
            Assert.IsNotNull(texture);
            Assert.AreEqual((window ? 6 : 9, window ? 4 : 6), (texture.Width, texture.Height));
            VerifySharedGpuTexturePixels(texture, Verify);
            Assert.IsTrue(pipeline.SyncGpuToCpuIfNeeded(30));
            using var cap = compositor.CaptureLatestFrame();
            Assert.IsNotNull(cap);
            Verify(cap.Pixels, cap.Stride);
            _ = reader.RequestCpu();
        }
        using var frame = compositor.ProduceNextFrame();
        Assert.IsNotNull(frame);
        Assert.AreEqual((window ? 6 : 9, window ? 4 : 6), (frame.Width, frame.Height));
        Verify(frame.Pixels, frame.Stride);
    }

    [TestMethod]
    public void ClippedDownscalePreservesAdjacentSurfaceAndRejectsZeroOrOversizedRegions()
    {
        using var compositor = new FrameCompositor();
        using var pipeline = new GfxSurfacePipeline(compositor, () => { }, _ => { }, forceSoftwareRendering: true);
        var channel = ConfirmGraphics(pipeline, 0xA0601u);
        Assert.IsTrue(pipeline.ResetGraphics(4, 2, 10));
        Assert.IsTrue(pipeline.CreateSurface(1, 2, 2, GfxSurfacePixelFormat.Xrgb8888));
        Assert.IsTrue(pipeline.CreateSurface(2, 6, 4, GfxSurfacePixelFormat.Xrgb8888));
        pipeline.MapSurfaceToOutput(1, 0, 0, 10);
        pipeline.MapSurfaceToScaledOutput(2, 2, 0, 3, 2, 10);
        pipeline.StartFrame(1, 1);
        pipeline.SolidFill(1, 1, 2, 3, [new HvRdpRect(0, 0, 2, 2)]);
        pipeline.SolidFill(2, 4, 5, 6, [new HvRdpRect(3, 3, 4, 4)]);
        _ = pipeline.EndFrame(1, 20);
        using var f = compositor.ProduceNextFrame();
        Assert.IsNotNull(f);
        AssertPixelEquals(f.Pixels, f.Stride, 0, 1, 1, 2, 3, 255);
        AssertPixelEquals(f.Pixels, f.Stride, 3, 1, 4, 5, 6, 255);
        Assert.ThrowsExactly<HvRdpProtocolException>(() => SendGraphics(channel, 0x17, new byte[20]));
        Assert.ThrowsExactly<HvRdpProtocolException>(() => pipeline.MapSurfaceToScaledWindow(1, 8, 3, 2, 8, 8, 11));
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void WireToSurfaceNsCodecPublishesTopDownRowsAfterResize(bool software)
    {
        uint mask = 0;
        using var compositor = new FrameCompositor();
        using var pipeline = new GfxSurfacePipeline(compositor, () => { }, bit => mask |= bit, forceSoftwareRendering: software);
        var channel = ConfirmGraphics(pipeline, 0xB0200u);
        for (int i = 1; i <= 2; i++)
        {
            int width = 2 * i;
            Assert.IsTrue(pipeline.ResetGraphics(width, 2, 10));
            Assert.IsTrue(pipeline.CreateSurface(1, width, 2, GfxSurfacePixelFormat.Xrgb8888));
            pipeline.MapSurfaceToOutput(1, 0, 0, 10);
            pipeline.StartFrame(1, (uint)i);
            int plane = width * 2;
            var body = new byte[17 + 20 + 3 * plane];
            body[0] = 1;
            body[2] = 1;
            body[4] = 0x20;
            body[9] = (byte)width;
            body[11] = 2;
            body[13] = (byte)(body.Length - 17);
            body[17] = body[21] = body[25] = (byte)plane;
            body[33] = 3;
            body.AsSpan(37, width).Fill(50);
            body.AsSpan(37 + width, width).Fill(200);
            SendGraphics(channel, 1, body);
            _ = pipeline.EndFrame((uint)i, 20);
            using var frame = compositor.ProduceNextFrame();
            Assert.IsNotNull(frame);
            Assert.AreEqual(width, frame.Width);
            AssertPixelEquals(frame.Pixels, frame.Stride, 0, 0, 50, 50, 50, 255);
            AssertPixelEquals(frame.Pixels, frame.Stride, width - 1, 1, 200, 200, 200, 255);
            Assert.AreEqual(RdpgfxObservedCodecBits.NsCodec, mask);
        }
    }

    [TestMethod]
    public void DisplayCapsRejectInvalidAndOversizedLayoutsWithoutLosingNextRequest()
    {
        var errors = new List<uint>();
        int sent = 0;
        var channel = new DispChannel(() => { }, errors.Add);
        channel.AcceptChannel(1, _ => sent++);
        channel.OnOpen();
        channel.OnDataReceived([5,0,0,0, 20,0,0,0, 1,0,0,0, 0,0,0,0, 0,32,0,0]);
        channel.RequestResize(1920, 1080, 100, 10);
        channel.OnDataReceived([5,0,0,0, 20,0,0,0, 2,0,0,0, 0,4,0,0, 0,4,0,0]);
        channel.RequestResize(2560, 1440, 100, 20);
        channel.RequestResize(1920, 1080, 100, 30);
        channel.DrainPendingEventsOutsideLocks();
        CollectionAssert.AreEqual(new uint[] { 87, 87 }, errors);
        Assert.AreEqual(1, sent);
    }
}

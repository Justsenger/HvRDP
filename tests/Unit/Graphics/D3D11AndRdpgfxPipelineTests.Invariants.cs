using System.Buffers.Binary;
using HvRDP.Channels;
using HvRDP.Codecs;
using HvRDP.Graphics;
using HvRDP.Memory;
using OutputStep = HvRDP.Graphics.DxgiVideoMftDecoder.OutputStep;

namespace HvRDP.Tests;

public sealed unsafe partial class D3D11AndRdpgfxPipelineTests
{
    [TestMethod]
    public void AuxiliarySamplingUsesCodedRowsButNeverTexturePitchAsVisibleWidth()
    {
        Assert.AreEqual(1680u, GfxSurfacePipeline.AuxiliaryWidth(1680, 1792));
        Assert.AreEqual(3440u, GfxSurfacePipeline.AuxiliaryWidth(3440, 3584));
        Assert.AreEqual(1680u, GfxSurfacePipeline.AuxiliaryWidth(1679, 1792));
        Assert.AreEqual(1696u, D3D11Backend.AuxiliaryWidth(1680, 1792, isV2: true));
        Assert.AreEqual(3456u, D3D11Backend.AuxiliaryWidth(3440, 3584, isV2: true));
        Assert.AreEqual(1696u, D3D11Backend.AuxiliaryWidth(1679, 1792, isV2: true));
        foreach (uint pass in new uint[] { 0, 1 })
        {
            var cb = GfxSurfacePipeline.SamplingParameters(1920, 1080, 1920, pass, 1088);
            Assert.AreEqual(0u, cb.DstLeft | cb.DstTop);
            Assert.AreEqual(1080u, cb.SurfH);
            Assert.AreEqual(1088u, cb.DstBottom);
            for (uint y = 1072; y < 1080; ++y)
                Assert.IsLessThan(cb.DstBottom, (y / 16) * 16 + 8 + (y % 16) / 2);
        }
        bool? shared = null;
        Assert.IsTrue(GfxSurfacePipeline.SharedAuxiliary(ref shared, false, true, [0,0,1,0x41,0xe0]));
        Assert.IsTrue(GfxSurfacePipeline.SharedAuxiliary(ref shared, false, true, H264Idr1));
        Assert.IsTrue(GfxSurfacePipeline.SharedAuxiliary(ref shared, true, true, H264Idr1));
    }

    [TestMethod, TestCategory("HardwareGpu")]
    public void Avc444V1UpdatesBottomChromaOfCropped1080pVideo()
    {
        // Baseline level 4.0, 120 by 68 macroblocks, bottom crop of 8 rows.
        static byte[] Picture(byte top, byte bottom)
        {
            byte[] header = [0,0,0,1,0x67,0x42,0xc0,0x28,0xda,0x01,0xe0,0x08,0x9f,0x95,
                0,0,0,1,0x68,0xce,0x3c,0x80];
            var bytes = new List<byte>(36000);
            bytes.AddRange(header);
            var samples = new byte[384];
            samples.AsSpan(0, 128).Fill(top);
            samples.AsSpan(128, 128).Fill(bottom);
            samples.AsSpan(256, 128).Fill(128);
            for (int row = 0; row < 68; row++)
            {
                bytes.AddRange([0,0,0,1,0x65]);
                string first = Convert.ToString(row * 120 + 1, 2);
                string bits = first.PadLeft(2 * first.Length - 1, '0') + "011100001001010" + "000011010";
                bits = bits.PadRight((bits.Length + 7) & ~7, '0');
                for (int i = 0; i < bits.Length; i += 8)
                    bytes.Add(Convert.ToByte(bits.Substring(i, 8), 2));
                bytes.AddRange(samples);
                // I16x16 DC, no residuals. The I_PCM neighbour predicts nC = 16.
                bytes.AddRange([0x26,0x19]);
                for (int col = 2; col < 119; col++) bytes.Add(0x39);
                bytes.Add(0x3c);
            }
            return bytes.ToArray();
        }

        using var compositor = new FrameCompositor();
        using var pipeline = new GfxSurfacePipeline(compositor, () => { }, _ => { });
        using var sub = pipeline.SubscribeGpuFrames(() => { }, out _);
        Assert.IsTrue(pipeline.CanDecodeH264);
        Assert.IsTrue(pipeline.ResetGraphics(1920,1080,1));
        Assert.IsTrue(pipeline.CreateSurface(0,1920,1080,GfxSurfacePixelFormat.Xrgb8888));
        pipeline.MapSurfaceToOutput(0,0,0,2);
        HvRdpRect full = new(0,0,1920,1080);
        pipeline.StartFrame(1,1);
        pipeline.WireToSurfaceAvc444(0,false,0,[full],Picture(128,128),[full],Picture(90,190));
        _ = pipeline.EndFrame(1,3);
        Assert.IsTrue(pipeline.SyncGpuToCpuIfNeeded(4));
        using var frame = compositor.CaptureLatestFrame();
        Assert.IsNotNull(frame);
        Assert.IsGreaterThan((byte)190,frame.Pixels[1057 * frame.Stride + 6]);
        for (int y = 1072; y < 1080; y++)
            Assert.IsTrue(frame.Pixels.Slice((y - 16) * frame.Stride,7680)
                .SequenceEqual(frame.Pixels.Slice(y * frame.Stride,7680)), $"Row {y}");
    }

    [TestMethod, TestCategory("HardwareGpu")]
    public void DeviceLossRebuildsOnceThenRendersTheNextDesktopOnCpu()
    {
        Assert.IsFalse(GfxSurfacePipeline.SupportsVideo(true, 0x800, true));
        Assert.IsFalse(GfxSurfacePipeline.SupportsVideo(false, 0, true));
        Assert.IsFalse(GfxSurfacePipeline.SupportsVideo(false, 0x800, false));
        Assert.IsTrue(GfxSurfacePipeline.SupportsVideo(false, 0x800, true));
        using var compositor = new FrameCompositor();
        long now = 1;
        using var pipeline = new GfxSurfacePipeline(compositor, () => { }, _ => { }, nowMs: () => now);
        Assert.IsTrue(pipeline.IsHardwareD3D11);
        Assert.IsFalse(pipeline.RecoverDevice(unchecked((int)0x80004005)));
        Assert.IsTrue(pipeline.ResetGraphics(64,64,1));
        Assert.IsTrue(pipeline.CreateSurface(0,64,64,GfxSurfacePixelFormat.Xrgb8888));
        Assert.IsTrue(pipeline.RecoverDevice(unchecked((int)0x887A0005)));
        Assert.IsTrue(pipeline.IsHardwareD3D11);
        Assert.AreEqual(0, pipeline.DeviceStatus);
        now += 1_000;
        Assert.IsTrue(pipeline.RecoverDevice(unchecked((int)0x887A0007)));
        Assert.IsTrue(pipeline.IsHardwareD3D11);
        Assert.AreEqual(0, pipeline.DeviceStatus);
        now += 1_000;
        Assert.IsTrue(pipeline.RecoverDevice(unchecked((int)0x887A0006)));
        Assert.IsFalse(pipeline.IsHardwareD3D11 || pipeline.CanDecodeH264 || pipeline.CanDecodeHevc);
        Assert.IsTrue(pipeline.ResetGraphics(64,64,10));
        Assert.IsTrue(pipeline.CreateSurface(0,64,64,GfxSurfacePixelFormat.Xrgb8888));
        pipeline.MapSurfaceToOutput(0,0,0,11);
        pipeline.StartFrame(12,1);
        pipeline.SolidFill(0,10,20,30,[new(0,0,64,64)]);
        _ = pipeline.EndFrame(1,13);
        using var frame = compositor.CaptureLatestFrame();
        Assert.IsNotNull(frame);
        AssertPixelEquals(frame.Pixels,frame.Stride,3,5,10,20,30,255);
        now += 1_000_000;
        pipeline.ResetConnection(true);
        Assert.IsFalse(pipeline.IsHardwareD3D11 || pipeline.CanDecodeH264 || pipeline.CanDecodeHevc);
    }

    [TestMethod, TestCategory("HardwareGpu")]
    public void DiscardingAnEntireGenerationOfGpuFramesCannotExhaustThePool()
    {
        Assert.IsTrue(SharedTexturePool.Abandoned(0x80));
        Assert.IsFalse(SharedTexturePool.Abandoned(0x102));
        using var compositor = new FrameCompositor();
        using var pipeline = new GfxSurfacePipeline(compositor, () => { }, _ => { });
        using var sub = pipeline.SubscribeGpuFrames(() => { }, out var reader);
        Assert.IsTrue(pipeline.ResetGraphics(64,64,1));
        Assert.IsTrue(pipeline.CreateSurface(0,64,64,GfxSurfacePixelFormat.Xrgb8888));
        pipeline.MapSurfaceToOutput(0,0,0,2);
        bool Publish(uint id)
        {
            pipeline.StartFrame(id,id);
            pipeline.SolidFill(0,(byte)id,20,30,[new(0,0,64,64)]);
            _ = pipeline.EndFrame(id,id < 6 ? 10 + id : 110 + id);
            using var discarded = reader.TakeLatest();
            return discarded != null;
        }
        for (uint id = 1; id <= 4; id++) Assert.IsTrue(Publish(id));
        Assert.IsFalse(Publish(5));
        _ = Publish(6);
        Assert.IsTrue(Publish(7));
    }

    [TestMethod]
    public void WireContextsAndSurfacesDoNotOutliveTheirGraphicsChannel()
    {
        using var compositor = new FrameCompositor();
        using var codecs = new GfxSoftwareCodecProvider();
        using var pipeline = new GfxSurfacePipeline(compositor, () => { }, _ => { },
            softwareCodecs: codecs, forceSoftwareRendering: true);
        var gfx = new RdpgfxChannel(pipeline, HvRdpQualityMode.Quality, _ => { });
        var channel = gfx.AcceptChannel(1, _ => { })!;
        channel.OnOpen();
        byte[] body = new byte[12];
        BinaryPrimitives.WriteUInt32LittleEndian(body, RdpgfxCapVersions.V115);
        body[4] = 4;
        body[8] = (byte)RdpgfxCapsFlags.AvcDisabled;
        SendGraphics(channel, 0x13, body);
        SendGraphics(channel, 9, [7,0,64,0,64,0,0x20]);
        var encoded = ProgressiveTestEncoder.EncodeSimpleFrame(new byte[16384], [new(0,0,64,64)]);
        var packet = new byte[13 + encoded.Length];
        packet[0] = 7;
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(2), RdpgfxCodecIds.CaProgressive);
        packet[8] = 0x20;
        BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(9), encoded.Length);
        encoded.CopyTo(packet, 13);
        packet[7] = 1;
        SendGraphics(channel, 2, packet);
        packet[7] = 2;
        SendGraphics(channel, 2, packet);
        Assert.AreEqual(2, codecs.ProgressiveContexts);
        SendGraphics(channel, 3, [7,0,0,0,0,1]);
        Assert.AreEqual(1, codecs.ProgressiveContexts);
        SendGraphics(channel, 3, [7,0,0,0,0,1]);
        Assert.AreEqual(1, codecs.ProgressiveContexts);
        channel.OnClose();
        Assert.AreEqual(0, codecs.ProgressiveContexts);
        var next = gfx.AcceptChannel(2, _ => { })!;
        next.OnOpen();
        SendGraphics(next, 0x13, body);
        SendGraphics(next, 2, packet);
        Assert.AreEqual(0, codecs.ProgressiveContexts);
        next.OnClose();
    }

    [TestMethod, TestCategory("HardwareGpu")]
    public void LateGpuSubscriberNotifiesBothReadersAndMayQueryDimensionsFromAnotherThread()
    {
        using var compositor = new FrameCompositor();
        bool outside = false;
        GfxSurfacePipeline? current = null;
        using var pipeline = new GfxSurfacePipeline(compositor, () => { }, _ => { },
            (_, _) => outside = Task.Run(() => current!.DeviceStatus).Wait(TimeSpan.FromSeconds(2)));
        current = pipeline;
        int first = 0, second = 0;
        using var a = pipeline.SubscribeGpuFrames(() => first++, out _);
        Assert.IsTrue(pipeline.ResetGraphics(64,64,1));
        Assert.IsTrue(pipeline.CreateSurface(0,64,64,GfxSurfacePixelFormat.Xrgb8888));
        pipeline.MapSurfaceToOutput(0,0,0,2);
        pipeline.StartFrame(1,1);
        pipeline.SolidFill(0,10,20,30,[new(0,0,64,64)]);
        _ = pipeline.EndFrame(1,3);
        first = 0;
        outside = false;
        using var b = pipeline.SubscribeGpuFrames(() => second++, out _);
        Assert.IsTrue(outside);
        Assert.AreEqual(1, first);
        Assert.AreEqual(1, second);
    }

    private struct BufferedOutput(params OutputStep[] steps) : DxgiVideoMftDecoder.IOutputSource
    {
        internal int Reads;
        public OutputStep Read() => steps[Reads++];
    }

    [TestMethod]
    public void TransformDrainsMultipleFramesAndRetriesOnlyBackpressure()
    {
        var output = new BufferedOutput(OutputStep.Retry, OutputStep.Copied, OutputStep.Copied, OutputStep.NeedInput);
        Assert.AreEqual(1, DxgiVideoMftDecoder.Drain(ref output));
        Assert.AreEqual(4, output.Reads);
        output = new(OutputStep.NeedInput);
        Assert.AreEqual(0, DxgiVideoMftDecoder.Drain(ref output));
        output = new(OutputStep.Copied, OutputStep.Failed);
        Assert.AreEqual(-1, DxgiVideoMftDecoder.Drain(ref output));
        Assert.IsTrue(DxgiVideoMftDecoder.CanRetry(unchecked((int)0xC00D36B5),0));
        Assert.IsFalse(DxgiVideoMftDecoder.CanRetry(unchecked((int)0xC00D36B5),2));
        Assert.IsFalse(DxgiVideoMftDecoder.CanRetry(-1,0));
        Assert.IsTrue(DxgiVideoMftDecoder.StripLeadingH264Aud([0,0,1,9,0x10]).IsEmpty);
        Assert.AreEqual(7,DxgiVideoMftDecoder.GetLeadingHevcAudLength([0,0,0,1,0x46,1,0x50]));
    }

    internal static bool IsMta() => CoGetApartmentType(out int apartment,out _) == 0 && apartment == 1;
}

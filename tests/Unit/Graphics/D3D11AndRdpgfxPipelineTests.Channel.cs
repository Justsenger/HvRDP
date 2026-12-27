using System.Buffers.Binary;
using HvRDP.Channels;
using HvRDP.Graphics;
using HvRDP.Memory;

namespace HvRDP.Tests;

public sealed unsafe partial class D3D11AndRdpgfxPipelineTests
{
    [TestMethod, TestCategory("HardwareGpu")]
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

    [TestMethod, TestCategory("HardwareGpu")]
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
}

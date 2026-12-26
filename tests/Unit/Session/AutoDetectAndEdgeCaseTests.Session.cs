using System.Buffers.Binary;
using HvRDP.Channels;
using HvRDP.Graphics;
using HvRDP.Memory;
using HvRDP.Protocol;
using HvRDP.Transport;

namespace HvRDP.Tests;

public sealed partial class AutoDetectAndEdgeCaseTests
{
    [TestMethod]
    public async Task HandshakeAndSteadyState_AutoDetectEndToEnd_MessageChannelAndSlowPathShareDataFallback()
    {
        const ushort userCh = 1007;
        const ushort ioCh = 1003;
        const ushort msgCh = 1008;
        const uint shareId = 0x000103EAu;

        // Part A: WaitForDemandActiveAsync (Connect-Time Auto-Detect interleaved between Licensing and DemandActive)
        await using (var hsSession = new HvRdpSession(new HvRdpSessionOptions
        {
            VmId = Guid.Parse("fee8fe15-b4c8-4dbe-bcbb-9e01cdf5618d"),
            EnhancedMode = true,
            Width = 1024,
            Height = 768,
        }))
        {
            using var inboundHandshake = new MemoryStream();

            // 1) Licensing ERROR_ALERT (bMsgType = 0xFF, wMsgSize = 16)
            byte[] licenseOk = new byte[4 + 16];
            BinaryPrimitives.WriteUInt16LittleEndian(licenseOk.AsSpan(0, 2), RdpActivationAndPdu.SecLicensePkt);
            licenseOk[4] = 0xFF; // ERROR_ALERT
            licenseOk[5] = 0x03;
            BinaryPrimitives.WriteUInt16LittleEndian(licenseOk.AsSpan(6, 2), 16);
            BinaryPrimitives.WriteUInt32LittleEndian(licenseOk.AsSpan(8, 4), 0x00000007u); // ERR_NO_LICENSE_SERVER
            inboundHandshake.Write(BuildMcsSendDataIndicationTpkt(userCh, ioCh, licenseOk));

            // 2) MessageChannel SEC_HEARTBEAT (0x4000) + Connect-Time RTT + BW_START + BW_PAYLOAD(1992 -> 2000) + BW_STOP + NetChar(0x08C0)
            inboundHandshake.Write(BuildMcsSendDataIndicationTpkt(userCh, msgCh, WrapBasicSec(RdpActivationAndPdu.SecHeartbeat, [0x00, 0xFF, 0x05, 0x05])));
            inboundHandshake.Write(BuildMcsSendDataIndicationTpkt(userCh, msgCh, WrapBasicSec(RdpActivationAndPdu.SecAutodetectReq, [0x06, 0x00, 0x11, 0x00, 0x01, 0x10])));
            inboundHandshake.Write(BuildMcsSendDataIndicationTpkt(userCh, msgCh, WrapBasicSec(RdpActivationAndPdu.SecAutodetectReq, [0x06, 0x00, 0x12, 0x00, 0x14, 0x10])));

            byte[] payload1992 = new byte[8 + 1992];
            payload1992[0] = 0x08;
            BinaryPrimitives.WriteUInt16LittleEndian(payload1992.AsSpan(2, 2), 0x0013);
            BinaryPrimitives.WriteUInt16LittleEndian(payload1992.AsSpan(4, 2), RdpAutoDetect.BwPayloadRequestType);
            BinaryPrimitives.WriteUInt16LittleEndian(payload1992.AsSpan(6, 2), 1992);
            inboundHandshake.Write(BuildMcsSendDataIndicationTpkt(userCh, msgCh, WrapBasicSec(RdpActivationAndPdu.SecAutodetectReq, payload1992)));

            inboundHandshake.Write(BuildMcsSendDataIndicationTpkt(userCh, msgCh, WrapBasicSec(RdpActivationAndPdu.SecAutodetectReq, [0x08, 0x00, 0x14, 0x00, 0x2B, 0x00, 0x00, 0x00])));

            byte[] netChar = new byte[18];
            netChar[0] = 0x12;
            BinaryPrimitives.WriteUInt16LittleEndian(netChar.AsSpan(2, 2), 0x0015);
            BinaryPrimitives.WriteUInt16LittleEndian(netChar.AsSpan(4, 2), RdpAutoDetect.NetCharResultsBaseRttBwAvgRtt);
            BinaryPrimitives.WriteUInt32LittleEndian(netChar.AsSpan(6, 4), 1u);
            BinaryPrimitives.WriteUInt32LittleEndian(netChar.AsSpan(10, 4), 350_000u);
            BinaryPrimitives.WriteUInt32LittleEndian(netChar.AsSpan(14, 4), 2u);
            inboundHandshake.Write(BuildMcsSendDataIndicationTpkt(userCh, msgCh, WrapBasicSec(RdpActivationAndPdu.SecAutodetectReq, netChar)));

            // 3) Demand Active PDU on ioChannelId
            inboundHandshake.Write(BuildMcsSendDataIndicationTpkt(userCh, ioCh, BuildMinimalDemandActivePdu(shareId, 1024, 768)));
            inboundHandshake.Position = 0;

            using var outboundHandshake = new MemoryStream();
            await using var hsTransport = new VmConnectTransport(inboundHandshake, outboundHandshake);
            var recvBuf = new HvRdpSession.TransportReadBuffer();
            var staticMux = new StaticChannelMux((_, _) => { });
            var autoDetect = new RdpAutoDetect(hsSession.SetAutoDetectMetricsInternal);

            DemandActiveInfo demand = await hsSession.WaitForDemandActiveAsync(
                hsTransport,
                recvBuf,
                staticMux,
                new FastPathCodec(),
                new NullFastPathSink(),
                autoDetect,
                userCh,
                ioCh,
                msgCh,
                securityLayer: null,
                CancellationToken.None);

            Assert.AreEqual(shareId, demand.ShareId);
            Assert.AreEqual(350_000u, hsSession.DetectedBandwidthKbps);
            Assert.AreEqual(2u, hsSession.DetectedAverageRttMs);
            Assert.AreEqual(1u, hsSession.DetectedBaseRttMs);

            List<(ushort ChannelId, byte[] Payload)> sentFrames = ParseClientMcsSendDataRequests(outboundHandshake.ToArray());
            Assert.HasCount(2, sentFrames);

            // Frame 0: RTT Measure Response (6 bytes) on msgCh with SEC_AUTODETECT_RSP
            Assert.AreEqual(msgCh, sentFrames[0].ChannelId);
            Assert.AreEqual(RdpActivationAndPdu.SecAutodetectRsp, BinaryPrimitives.ReadUInt16LittleEndian(sentFrames[0].Payload.AsSpan(0, 2)));
            CollectionAssert.AreEqual(new byte[] { 0x06, 0x01, 0x11, 0x00, 0x00, 0x00 }, sentFrames[0].Payload[4..]);

            // Frame 1: BW Measure Results (14 bytes, responseType=0x0003, byteCount=2000) on msgCh with SEC_AUTODETECT_RSP
            Assert.AreEqual(msgCh, sentFrames[1].ChannelId);
            Assert.AreEqual(RdpActivationAndPdu.SecAutodetectRsp, BinaryPrimitives.ReadUInt16LittleEndian(sentFrames[1].Payload.AsSpan(0, 2)));
            ReadOnlySpan<byte> bwRes = sentFrames[1].Payload.AsSpan(4);
            Assert.AreEqual(14, bwRes.Length);
            Assert.AreEqual(RdpAutoDetect.BwResultsConnectTime, BinaryPrimitives.ReadUInt16LittleEndian(bwRes[4..6]));
            Assert.AreEqual(2000u, BinaryPrimitives.ReadUInt32LittleEndian(bwRes[10..14]));
        }

        // Part B: Steady-State Slow-Path Share Data fallback (messageChannelId == 0: PDUTYPE2_AUTODETECT_REQUEST 0x32 -> PDUTYPE2_AUTODETECT_RESPONSE 0x33)
        await using (var steadySession = new HvRdpSession(new HvRdpSessionOptions
        {
            VmId = Guid.Parse("fee8fe15-b4c8-4dbe-bcbb-9e01cdf5618d"),
            EnhancedMode = true,
            Width = 1024,
            Height = 768,
        }))
        {
            using var s2c = new MemoryStream();
            // 1) Slow-Path 0x32 Continuous RTT Measure Request (0x0001)
            s2c.Write(BuildMcsSendDataIndicationTpkt(userCh, ioCh, BuildServerShareDataPdu(shareId, RdpActivationAndPdu.PduType2AutodetectRequest, [0x06, 0x00, 0x21, 0x00, 0x01, 0x00])));
            // 2) Slow-Path 0x32 Continuous BW_START (0x0014) -> FastPath Pointer Position frame -> Continuous BW_STOP (0x0429)
            s2c.Write(BuildMcsSendDataIndicationTpkt(userCh, ioCh, BuildServerShareDataPdu(shareId, RdpActivationAndPdu.PduType2AutodetectRequest, [0x06, 0x00, 0x22, 0x00, 0x14, 0x00])));
            byte[] fpPtrPos = [0x00, 0x09, 0x08, 0x04, 0x00, 0x64, 0x00, 0x64, 0x00]; // 9-byte FastPath Pointer Position update
            s2c.Write(fpPtrPos);
            byte[] stopTpkt = BuildMcsSendDataIndicationTpkt(userCh, ioCh, BuildServerShareDataPdu(shareId, RdpActivationAndPdu.PduType2AutodetectRequest, [0x06, 0x00, 0x23, 0x00, 0x29, 0x04]));
            s2c.Write(stopTpkt);

            // 3) Slow-Path 0x32 NetChar Result 0x0880 (bw = 180_000 Kbps, avgRtt = 1 ms) + Slow-Path 0x33 Response
            byte[] net0880 = new byte[14];
            net0880[0] = 0x0E;
            BinaryPrimitives.WriteUInt16LittleEndian(net0880.AsSpan(2, 2), 0x0024);
            BinaryPrimitives.WriteUInt16LittleEndian(net0880.AsSpan(4, 2), RdpAutoDetect.NetCharResultsBwAvgRtt);
            BinaryPrimitives.WriteUInt32LittleEndian(net0880.AsSpan(6, 4), 180_000u);
            BinaryPrimitives.WriteUInt32LittleEndian(net0880.AsSpan(10, 4), 1u);
            s2c.Write(BuildMcsSendDataIndicationTpkt(userCh, ioCh, BuildServerShareDataPdu(shareId, RdpActivationAndPdu.PduType2AutodetectRequest, net0880)));
            s2c.Write(BuildMcsSendDataIndicationTpkt(userCh, ioCh, BuildServerShareDataPdu(shareId, RdpActivationAndPdu.PduType2AutodetectResponse, RdpAutoDetect.BuildRttMeasureResponse(0x0025))));
            s2c.Write(BuildMcsDisconnectProviderUltimatumTpkt(reason: 1));
            s2c.Position = 0;

            using var c2s = new MemoryStream();
            HvRdpDisconnectInfo disc = await steadySession.RunSteadyStateForTestingAsync(
                s2c,
                c2s,
                userCh,
                ioCh,
                messageChannelId: 0,
                shareId,
                ReadOnlyMemory<ushort>.Empty);

            Assert.AreEqual(HvRdpErrorCode.None, disc.ErrorCode);
            Assert.IsFalse(disc.CancelledByCaller);
            Assert.AreEqual(180_000u, steadySession.DetectedBandwidthKbps);
            Assert.AreEqual(1u, steadySession.DetectedAverageRttMs);

            List<(ushort ChannelId, byte[] Payload)> sent = ParseClientMcsSendDataRequests(c2s.ToArray());
            Assert.HasCount(2, sent);
            Assert.AreEqual(ioCh, sent[0].ChannelId);
            Assert.AreEqual(RdpActivationAndPdu.PduType2AutodetectResponse, sent[0].Payload[14]);
            CollectionAssert.AreEqual(new byte[] { 0x06, 0x01, 0x21, 0x00, 0x00, 0x00 }, sent[0].Payload[18..]);

            Assert.AreEqual(ioCh, sent[1].ChannelId);
            Assert.AreEqual(RdpActivationAndPdu.PduType2AutodetectResponse, sent[1].Payload[14]);
            ReadOnlySpan<byte> contRes = sent[1].Payload.AsSpan(18);
            Assert.AreEqual(RdpAutoDetect.BwResultsContinuous, BinaryPrimitives.ReadUInt16LittleEndian(contRes[4..6]));
            uint expectedContBytes = (uint)(fpPtrPos.Length + stopTpkt.Length);
            Assert.AreEqual(expectedContBytes, BinaryPrimitives.ReadUInt32LittleEndian(contRes[10..14]));
        }
    }

    [TestMethod]
    public async Task DesktopScaleModeChanged_And_GfxCapsConfirmed_DispatchOutsideInternalLocksPostConnected()
    {
        const ushort userCh = 1007;
        const ushort ioCh = 1003;
        const ushort drdynvcCh = 1004;
        const uint shareId = 0x000103EAu;

        await using var session = new HvRdpSession(new HvRdpSessionOptions
        {
            VmId = Guid.Parse("fee8fe15-b4c8-4dbe-bcbb-9e01cdf5618d"),
            EnhancedMode = true,
            Width = 1024,
            Height = 768,
            ForceSoftwareRendering = true,
        });

        using var s2c = new AsyncPipeStream();
        using var c2s = new MemoryStream();

        bool connectedObserved = false;
        var scaleEvents = new List<bool>();
        var confirmedEvents = new List<uint>();

        var step1ScaleTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var step1ConfirmTcs = new TaskCompletionSource<uint>(TaskCreationOptions.RunContinuationsAsynchronously);
        var step2ResetScaleTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var step3Confirm115Tcs = new TaskCompletionSource<uint>(TaskCreationOptions.RunContinuationsAsynchronously);

        session.Connected += _ => connectedObserved = true;
        session.DesktopScaleModeChanged += () =>
        {
            Assert.IsTrue(connectedObserved, "DesktopScaleModeChanged must fire post-Connected when rdpgfx negotiates.");
            bool currentScale = session.RequiresLocalDesktopScale;
            scaleEvents.Add(currentScale);

            // Prove zero internal lock contention (_gfxEventGate / _gfxInitGate / _compositor) by synchronously
            // executing cross-thread session queries from a worker thread inside the Dispatcher callback!
            bool workerScale = Task.Run(() =>
            {
                _ = session.CaptureFrame();
                return session.RequiresLocalDesktopScale;
            }).GetAwaiter().GetResult();
            Assert.AreEqual(currentScale, workerScale);

            if (scaleEvents.Count == 1)
                step1ScaleTcs.TrySetResult(currentScale);
            else if (scaleEvents.Count == 2)
                step2ResetScaleTcs.TrySetResult(currentScale);
        };

        session.GfxCapsConfirmed += ver =>
        {
            Assert.IsTrue(connectedObserved);
            confirmedEvents.Add(ver);

            uint workerVer = Task.Run(() => session.NegotiatedGfxVersion).GetAwaiter().GetResult();
            Assert.AreEqual(ver, workerVer);

            if (ver == RdpgfxCapVersions.V81)
                step1ConfirmTcs.TrySetResult(ver);
            else if (ver == RdpgfxCapVersions.V115)
                step3Confirm115Tcs.TrySetResult(ver);
        };

        Task<HvRdpDisconnectInfo> runTask = session.RunSteadyStateForTestingAsync(
            s2c,
            c2s,
            userCh,
            ioCh,
            messageChannelId: 1008,
            shareId,
            new ushort[] { drdynvcCh });

        // 1. Open rdpgfx DVC (channelId = 1) over drdynvc after Connected, then send CAPS_CONFIRM(0x00080105 = Win8.1/2012R2)
        s2c.Enqueue(BuildDrdynvcCreateRequestTpkt(userCh, drdynvcCh, dvcId: 1, RdpgfxChannel.DvcChannelName));
        s2c.Enqueue(BuildDrdynvcZgfxUncompressedTpkt(userCh, drdynvcCh, dvcId: 1, BuildRdpgfxCapsConfirmPdu(RdpgfxCapVersions.V81, RdpgfxCapsFlags.SmallCache)));

        Assert.IsTrue(await step1ScaleTcs.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.AreEqual(RdpgfxCapVersions.V81, await step1ConfirmTcs.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.IsTrue(session.RequiresLocalDesktopScale);
        Assert.AreEqual(RdpgfxCapVersions.V81, session.NegotiatedGfxVersion);

        // 2. Send CAPS_RESET (0x001B) -> NegotiatedGfxVersion == 0, RequiresLocalDesktopScale transitions true -> false
        s2c.Enqueue(BuildDrdynvcZgfxUncompressedTpkt(userCh, drdynvcCh, dvcId: 1, BuildRdpgfxCapsResetPdu()));
        Assert.IsFalse(await step2ResetScaleTcs.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.AreEqual(0u, session.NegotiatedGfxVersion);
        Assert.IsFalse(session.RequiresLocalDesktopScale);

        // 3. Send CAPS_CONFIRM(0x000B0500 = 11.5) -> GfxCapsConfirmed(0x000B0500), RequiresLocalDesktopScale remains false (no spurious scale event)
        s2c.Enqueue(BuildDrdynvcZgfxUncompressedTpkt(userCh, drdynvcCh, dvcId: 1, BuildRdpgfxCapsConfirmPdu(RdpgfxCapVersions.V115, RdpgfxCapsFlags.AvcDisabled | RdpgfxCapsFlags.ScaledMapDisable)));
        Assert.AreEqual(RdpgfxCapVersions.V115, await step3Confirm115Tcs.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.IsFalse(session.RequiresLocalDesktopScale);

        s2c.Enqueue(BuildMcsDisconnectProviderUltimatumTpkt(reason: 1));
        s2c.Complete();

        HvRdpDisconnectInfo disc = await runTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(HvRdpErrorCode.None, disc.ErrorCode);
        CollectionAssert.AreEqual(new[] { true, false }, scaleEvents);
        CollectionAssert.AreEqual(new[] { RdpgfxCapVersions.V81, RdpgfxCapVersions.V115 }, confirmedEvents);
    }

    [TestMethod]
    public async Task RdpgfxV80ThinClientGate_And_InnerTlsUnreadPreReadRejection()
    {
        // 1. RDPGFX 8.0 ThinClient gate: must only set RdpgfxCapsFlags.ThinClient when (Quality == FrameRate && CanDecodeH264)
        using (var compositor = new FrameCompositor())
        {
            using var noH264Pipeline = new GfxSurfacePipeline(
                compositor,
                () => { },
                _ => { },
                forceDisableH264: true);
            Assert.IsFalse(noH264Pipeline.CanDecodeH264);

            var noH264Gfx = new RdpgfxChannel(noH264Pipeline, HvRdpQualityMode.FrameRate, (_, _) => { });
            _ = noH264Gfx.BuildCapsAdvertisePdu(out List<RdpgfxChannel.AdvertisedCapSet> advNoH264);
            RdpgfxChannel.AdvertisedCapSet v80NoH264 = advNoH264.Find(c => c.Version == RdpgfxCapVersions.V80);
            Assert.AreEqual(0u, v80NoH264.Flags, "V80 must NOT advertise ThinClient when hardware H.264 is unavailable/disabled.");

            using var hwCheckPipeline = new GfxSurfacePipeline(compositor, () => { }, _ => { });
            if (hwCheckPipeline.CanDecodeH264)
            {
                var hwGfx = new RdpgfxChannel(hwCheckPipeline, HvRdpQualityMode.FrameRate, (_, _) => { });
                _ = hwGfx.BuildCapsAdvertisePdu(out List<RdpgfxChannel.AdvertisedCapSet> advHw);
                RdpgfxChannel.AdvertisedCapSet v80Hw = advHw.Find(c => c.Version == RdpgfxCapVersions.V80);
                Assert.AreEqual(RdpgfxCapsFlags.ThinClient, v80Hw.Flags, "V80 must advertise ThinClient in FrameRate mode when H.264 is available.");
            }
        }

        // 2. Inner TLS pre-read check: X224_CC (PROTOCOL_SSL = 0x00000001) followed by unconsumed bytes must throw ProtocolViolation
        byte[] sslCc =
        [
            0x03, 0x00, 0x00, 0x13,
            0x0E, 0xD0, 0x00, 0x00, 0x12, 0x34, 0x00,
            0x02, 0x0F, 0x08, 0x00, 0x01, 0x00, 0x00, 0x00, // selectedProtocol = PROTOCOL_SSL (1)
        ];

        // Exact X224_CC with 0 trailing bytes -> passes EnsureNoUnreadBytesBeforeTlsUpgrade
        using (var cleanRead = new MemoryStream(sslCc))
        using (var cleanWrite = new MemoryStream())
        {
            await using var cleanTransport = new VmConnectTransport(cleanRead, cleanWrite);
            var cleanBuf = new HvRdpSession.TransportReadBuffer();
            ReadOnlyMemory<byte> ccFrame = await cleanBuf.ReadNextPduAsync(cleanTransport, expectTpktOnly: true, CancellationToken.None);
            Assert.IsTrue(X224Negotiation.TryParseConnectionConfirm(ccFrame.Span, out X224ConnectionConfirmResult res));
            Assert.AreEqual(RdpNegotiationProtocols.ProtocolSsl, res.SelectedProtocol);
            Assert.AreEqual(0, cleanBuf.UnreadByteCount);
            cleanBuf.EnsureNoUnreadBytesBeforeTlsUpgrade();
        }

        // X224_CC coalesced with 2 pre-read trailing bytes -> EnsureNoUnreadBytesBeforeTlsUpgrade throws ProtocolViolation
        byte[] coalesced = [.. sslCc, 0x16, 0x03];
        using (var dirtyRead = new MemoryStream(coalesced))
        using (var dirtyWrite = new MemoryStream())
        {
            await using var dirtyTransport = new VmConnectTransport(dirtyRead, dirtyWrite);
            var dirtyBuf = new HvRdpSession.TransportReadBuffer();
            ReadOnlyMemory<byte> ccFrame = await dirtyBuf.ReadNextPduAsync(dirtyTransport, expectTpktOnly: true, CancellationToken.None);
            Assert.IsTrue(X224Negotiation.TryParseConnectionConfirm(ccFrame.Span, out X224ConnectionConfirmResult res));
            Assert.AreEqual(RdpNegotiationProtocols.ProtocolSsl, res.SelectedProtocol);
            Assert.AreEqual(2, dirtyBuf.UnreadByteCount);

            var ex = Assert.ThrowsExactly<HvRdpProtocolException>(() => dirtyBuf.EnsureNoUnreadBytesBeforeTlsUpgrade());
            Assert.AreEqual(HvRdpErrorCode.ProtocolViolation, ex.ErrorCode);
        }
    }

    [TestMethod]
    public async Task SetErrorInfo_0x00010005_FollowedByDisconnectProviderUltimatum_ReportsNativeSubCodeAndNotCancelled()
    {
        const ushort userCh = 1007;
        const ushort ioCh = 1003;
        const uint shareId = 0x000103EAu;
        const uint expectedErrorInfo = 0x00010005u; // ERRINFO_RPC_INITIATED_DISCONNECT_BY_USER / session replaced

        await using var session = new HvRdpSession(new HvRdpSessionOptions
        {
            VmId = Guid.Parse("fee8fe15-b4c8-4dbe-bcbb-9e01cdf5618d"),
            EnhancedMode = true,
            Width = 1024,
            Height = 768,
            ForceSoftwareRendering = true,
        });

        var eventDiscTcs = new TaskCompletionSource<HvRdpDisconnectInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        session.Disconnected += info => eventDiscTcs.TrySetResult(info);

        byte[] errBody = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(errBody, expectedErrorInfo);

        using var s2c = new MemoryStream();
        s2c.Write(BuildMcsSendDataIndicationTpkt(userCh, ioCh, BuildServerShareDataPdu(shareId, pduType2: 0x2F, errBody))); // PDUTYPE2_SET_ERROR_INFO = 0x2F
        s2c.Write(BuildMcsDisconnectProviderUltimatumTpkt(reason: 1));
        s2c.Position = 0;

        using var c2s = new MemoryStream();
        HvRdpDisconnectInfo returnedDisc = await session.RunSteadyStateForTestingAsync(
            s2c,
            c2s,
            userCh,
            ioCh,
            messageChannelId: 1008,
            shareId,
            ReadOnlyMemory<ushort>.Empty);

        HvRdpDisconnectInfo eventDisc = await eventDiscTcs.Task.WaitAsync(TimeSpan.FromSeconds(3));

        Assert.AreEqual(expectedErrorInfo, returnedDisc.NativeSubCode);
        Assert.IsFalse(returnedDisc.CancelledByCaller);
        Assert.AreEqual(HvRdpErrorCode.None, returnedDisc.ErrorCode);

        Assert.AreEqual(expectedErrorInfo, eventDisc.NativeSubCode);
        Assert.IsFalse(eventDisc.CancelledByCaller);
        Assert.AreEqual(HvRdpErrorCode.None, eventDisc.ErrorCode);
    }
}

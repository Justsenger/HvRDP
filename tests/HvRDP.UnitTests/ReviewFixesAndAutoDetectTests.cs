using System.Buffers;
using System.Buffers.Binary;
using System.Text;
using System.Threading.Channels;
using HvRDP.Channels;
using HvRDP.Graphics.D3D11;
using HvRDP.Memory;
using HvRDP.Protocol;
using HvRDP.Security;
using HvRDP.Transport;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace HvRDP.UnitTests;

/// <summary>
/// Pre-integration review verification suite covering:
/// <list type="number">
/// <item>RDP8 Network Characteristics Auto-Detection (<c>MS-RDPBCGR §2.2.1.3.8 / §2.2.1.4.5 / §2.2.14</c>) across GCC, handshake, and steady state.</item>
/// <item><see cref="HvRdpSession.DesktopScaleModeChanged"/> and <see cref="HvRdpSession.GfxCapsConfirmed"/> lock-free Dispatcher delivery.</item>
/// <item>RDPGFX 8.0 <c>ThinClient &amp;&amp; enableAvc</c> gate and inner TLS pre-read residual-byte rejection.</item>
/// <item><c>SetErrorInfo(0x00010005)</c> + <c>MCS DisconnectProviderUltimatum</c> diagnostic propagation.</item>
/// </list>
/// </summary>
[TestClass]
public sealed partial class ReviewFixesAndAutoDetectTests
{
    [TestMethod]
    public void GccConference_EnhancedVsBasic_AutoDetectFlagAndMcsMsgChannel_AndChannelJoin()
    {
        StaticChannelDefinition[] defs =
        [
            new("drdynvc", GccConference.ChannelOptionInitialized | GccConference.ChannelOptionEncryptRdp | GccConference.ChannelOptionCompressRdp),
        ];

        // 1. Basic Session (enhancedMode == false): must NOT advertise 0x0080 or CS_MCS_MSGCHANNEL (0xC006)
        byte[] basicGcc = GccConference.BuildConferenceCreateRequest(
            width: 1024,
            height: 768,
            desktopScale: 100,
            selectedProtocol: RdpNegotiationProtocols.ProtocolHybrid,
            enhancedMode: false,
            staticChannels: defs,
            clientDigProductIdOverride: "11111111-2222-3333-4444-555555555555");

        ReadOnlySpan<byte> basicBlocks = ExtractClientGccUserDataBlocks(basicGcc);
        bool basicSawCore = false;
        bool basicSawMsgCh = false;
        WalkUserDataBlocks(basicBlocks, (type, body) =>
        {
            if (type == 0xC001)
            {
                basicSawCore = true;
                ushort earlyFlags = BinaryPrimitives.ReadUInt16LittleEndian(body.Slice(140, 2)); // offset 144 in block == 140 in body
                Assert.AreEqual(0, earlyFlags & 0x0080, "Basic session must not set RNS_UD_CS_SUPPORT_NETCHAR_AUTODETECT (0x0080).");
                Assert.AreEqual(0, earlyFlags & 0x0400, "Basic session must not set RNS_UD_CS_SUPPORT_HEARTBEAT_PDU (0x0400).");
            }
            else if (type == 0xC006)
            {
                basicSawMsgCh = true;
            }
        });
        Assert.IsTrue(basicSawCore);
        Assert.IsFalse(basicSawMsgCh, "Basic session must not write CS_MCS_MSGCHANNEL (0xC006).");

        // 2. Enhanced Session (enhancedMode == true): must set 0x0080 | 0x0400 and write 8-byte CS_MCS_MSGCHANNEL (0xC006, len=8, flags=0)
        byte[] enhGcc = GccConference.BuildConferenceCreateRequest(
            width: 1280,
            height: 720,
            desktopScale: 125,
            selectedProtocol: RdpNegotiationProtocols.ProtocolHybrid,
            enhancedMode: true,
            staticChannels: defs,
            clientDigProductIdOverride: "11111111-2222-3333-4444-555555555555");

        ReadOnlySpan<byte> enhBlocks = ExtractClientGccUserDataBlocks(enhGcc);
        bool enhSawCore = false;
        bool enhSawMsgCh = false;
        WalkUserDataBlocks(enhBlocks, (type, body) =>
        {
            if (type == 0xC001)
            {
                enhSawCore = true;
                ushort earlyFlags = BinaryPrimitives.ReadUInt16LittleEndian(body.Slice(140, 2));
                Assert.AreEqual(0x0480, earlyFlags & 0x0480, "Enhanced session must set both 0x0080 (AUTODETECT) and 0x0400 (HEARTBEAT).");
            }
            else if (type == 0xC006)
            {
                enhSawMsgCh = true;
                Assert.AreEqual(4, body.Length, "CS_MCS_MSGCHANNEL total block length must be 8 bytes (4-byte header + 4-byte flags).");
                Assert.AreEqual(0u, BinaryPrimitives.ReadUInt32LittleEndian(body));
            }
        });
        Assert.IsTrue(enhSawCore);
        Assert.IsTrue(enhSawMsgCh, "Enhanced session must emit CS_MCS_MSGCHANNEL (0xC006).");

        // 3. Parse server SC_MCS_MSGCHANNEL (0x0C04, len=6, channelId=1008) & verify MCS Channel Join
        byte[] serverGcc = BuildServerGccResponse(earlyCaps: 0u, ioChannelId: 1003, staticChannels: [1004], messageChannelId: 1008);
        Assert.IsTrue(GccConference.TryParseConferenceCreateResponse(serverGcc, out ServerGccConferenceInfo parsedGcc));
        Assert.IsFalse(parsedGcc.SkipChannelJoinSupported);
        Assert.AreEqual((ushort)1003, parsedGcc.IoChannelId);
        Assert.AreEqual((ushort)1008, parsedGcc.MessageChannelId);

        // Truncated SC_MCS_MSGCHANNEL (len=4 < 6) must be rejected
        byte[] malformedServerGcc = BuildServerGccResponseWithRawExtraBlock([0x04, 0x0C, 0x04, 0x00]);
        Assert.IsFalse(GccConference.TryParseConferenceCreateResponse(malformedServerGcc, out _));

        // Verify JoinMcsChannelAsync joins MessageChannelId (1008) cleanly
        byte[] joinConfirm = BuildMcsChannelJoinConfirmTpkt(userChannelId: 1007, channelId: 1008);
        using var readMs = new MemoryStream(joinConfirm);
        using var writeMs = new MemoryStream();
        var transport = new VmConnectTransport(readMs, writeMs);
        var recvBuf = new HvRdpSession.TransportReadBuffer();
        HvRdpSession.JoinMcsChannelAsync(transport, recvBuf, userChannelId: 1007, targetChannelId: 1008, CancellationToken.None).GetAwaiter().GetResult();

        byte[] writtenReq = writeMs.ToArray();
        CollectionAssert.AreEqual(McsSession.BuildChannelJoinRequestTpkt(1007, 1008), writtenReq);
        transport.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    [TestMethod]
    public void RdpAutoDetect_AllRequestResponseHeartbeatBranches_StandardRdpSec_And8ByteHeaderAccounting()
    {
        uint cbBw = 0;
        uint cbAvgRtt = 0;
        uint cbBaseRtt = 0;
        var ad = new RdpAutoDetect((bw, avg, baseRtt) =>
        {
            cbBw = bw;
            cbAvgRtt = avg;
            cbBaseRtt = baseRtt;
        });

        // Prepare matching StandardRdpSecurity server->client & client<-server pair
        byte[] clientRand = new byte[32];
        byte[] serverRand = new byte[32];
        for (int i = 0; i < 32; i++)
        {
            clientRand[i] = (byte)(i + 1);
            serverRand[i] = (byte)(0x80 + i);
        }
        var serverSec = new StandardRdpSecurity(StandardRdpSecurity.EncryptionMethod128Bit, StandardRdpSecurity.EncryptionLevelHigh, clientRand, serverRand, isServerSide: true);
        var clientSec = new StandardRdpSecurity(StandardRdpSecurity.EncryptionMethod128Bit, StandardRdpSecurity.EncryptionLevelHigh, clientRand, serverRand, isServerSide: false);

        // 1. SEC_HEARTBEAT (0x4000): Basic 4-byte header, encrypted StandardRdpSecurity header, AND unencrypted 4-byte header under StandardRdpSecurity
        byte[] basicHb = [0x00, 0x40, 0x00, 0x00, 0x00, 0xFF, 0x05, 0x05];
        Assert.IsTrue(ad.TryProcessMessageChannelPayload(basicHb, securityLayer: null, nowTickMs: 100, out byte[]? rsp));
        Assert.IsNull(rsp);

        byte[] encHb = serverSec.WrapSlowPathPayload(RdpActivationAndPdu.SecHeartbeat, [0x00, 0xFF, 0x05, 0x05]);
        Assert.IsTrue(ad.TryProcessMessageChannelPayload(encHb, clientSec, nowTickMs: 101, out rsp));
        Assert.IsNull(rsp);

        Assert.IsTrue(ad.TryProcessMessageChannelPayload(basicHb, clientSec, nowTickMs: 102, out rsp));
        Assert.IsNull(rsp);

        // Bogus SEC_ENCRYPT flag when no StandardRdpSecurity layer is active must fail cleanly
        byte[] bogusEnc = [0x08, 0x10, 0x00, 0x00, 1, 2, 3, 4, 5, 6, 7, 8];
        Assert.IsFalse(ad.TryProcessMessageChannelPayload(bogusEnc, securityLayer: null, nowTickMs: 103, out _));

        // 2. RTT Measure Request: Connect-Time (0x1001) & Continuous (0x0001, encrypted over StandardRdpSecurity)
        byte[] rttConnectReq = WrapBasicSec(RdpActivationAndPdu.SecAutodetectReq, [0x06, 0x00, 0x34, 0x12, 0x01, 0x10]);
        Assert.IsTrue(ad.TryProcessMessageChannelPayload(rttConnectReq, securityLayer: null, nowTickMs: 200, out rsp));
        CollectionAssert.AreEqual(new byte[] { 0x06, 0x01, 0x34, 0x12, 0x00, 0x00 }, rsp);

        byte[] rttContEncReq = serverSec.WrapSlowPathPayload(RdpActivationAndPdu.SecAutodetectReq, [0x06, 0x00, 0x78, 0x56, 0x01, 0x00]);
        Assert.IsTrue(ad.TryProcessMessageChannelPayload(rttContEncReq, clientSec, nowTickMs: 210, out rsp));
        CollectionAssert.AreEqual(new byte[] { 0x06, 0x01, 0x78, 0x56, 0x00, 0x00 }, rsp);

        // 3. Connect-Time Bandwidth Measurement (0x1014 -> 0x0002 -> 0x002B with payloadLength=0)
        // Must count headerLength (8) + payloadLength (3992) = 4000 bytes per payload PDU!
        Assert.IsTrue(ad.TryProcessRequestPdu([0x06, 0x00, 0x01, 0x00, 0x14, 0x10], nowTickMs: 1000, out rsp));
        Assert.IsNull(rsp);
        Assert.IsFalse(ad.BandwidthMeasureStarted);
        ad.RecordInboundFrameBytes(999); // Must NOT count frame bytes when BandwidthMeasureStarted == false
        Assert.AreEqual(0u, ad.BandwidthMeasureByteCount);

        byte[] bwPayload = new byte[8 + 3992];
        bwPayload[0] = 0x08;
        bwPayload[1] = 0x00;
        BinaryPrimitives.WriteUInt16LittleEndian(bwPayload.AsSpan(2, 2), 2);
        BinaryPrimitives.WriteUInt16LittleEndian(bwPayload.AsSpan(4, 2), RdpAutoDetect.BwPayloadRequestType);
        BinaryPrimitives.WriteUInt16LittleEndian(bwPayload.AsSpan(6, 2), 3992);
        Assert.IsTrue(ad.TryProcessRequestPdu(bwPayload, nowTickMs: 1005, out rsp));
        Assert.IsNull(rsp);
        Assert.AreEqual(4000u, ad.BandwidthMeasureByteCount);

        Assert.IsTrue(ad.TryProcessRequestPdu(bwPayload, nowTickMs: 1010, out rsp));
        Assert.AreEqual(8000u, ad.BandwidthMeasureByteCount);

        byte[] bwStopConnectEmpty = [0x08, 0x00, 0x09, 0x00, 0x2B, 0x00, 0x00, 0x00];
        Assert.IsTrue(ad.TryProcessRequestPdu(bwStopConnectEmpty, nowTickMs: 1025, out rsp));
        Assert.IsNotNull(rsp);
        Assert.HasCount(14, rsp);
        Assert.AreEqual((byte)0x0E, rsp[0]);
        Assert.AreEqual((byte)0x01, rsp[1]);
        Assert.AreEqual((ushort)9, BinaryPrimitives.ReadUInt16LittleEndian(rsp.AsSpan(2, 2)));
        Assert.AreEqual(RdpAutoDetect.BwResultsConnectTime, BinaryPrimitives.ReadUInt16LittleEndian(rsp.AsSpan(4, 2)));
        Assert.AreEqual(25u, BinaryPrimitives.ReadUInt32LittleEndian(rsp.AsSpan(6, 4)));
        Assert.AreEqual(8000u, BinaryPrimitives.ReadUInt32LittleEndian(rsp.AsSpan(10, 4)));

        // 4. Tunnel BW_START (0x0114) + Connect-Time BW_STOP (0x002B) carrying trailing payloadLength = 92 -> 8 + 92 = 100 bytes
        Assert.IsTrue(ad.TryProcessRequestPdu([0x06, 0x00, 0x0A, 0x00, 0x14, 0x01], nowTickMs: 2000, out _));
        byte[] bwStopWithPayload = new byte[8 + 92];
        bwStopWithPayload[0] = 0x08;
        bwStopWithPayload[1] = 0x00;
        BinaryPrimitives.WriteUInt16LittleEndian(bwStopWithPayload.AsSpan(2, 2), 0x000B);
        BinaryPrimitives.WriteUInt16LittleEndian(bwStopWithPayload.AsSpan(4, 2), RdpAutoDetect.BwStopConnectTime);
        BinaryPrimitives.WriteUInt16LittleEndian(bwStopWithPayload.AsSpan(6, 2), 92);
        Assert.IsTrue(ad.TryProcessRequestPdu(bwStopWithPayload, nowTickMs: 2040, out rsp));
        Assert.IsNotNull(rsp);
        Assert.AreEqual(RdpAutoDetect.BwResultsConnectTime, BinaryPrimitives.ReadUInt16LittleEndian(rsp.AsSpan(4, 2)));
        Assert.AreEqual(40u, BinaryPrimitives.ReadUInt32LittleEndian(rsp.AsSpan(6, 4)));
        Assert.AreEqual(100u, BinaryPrimitives.ReadUInt32LittleEndian(rsp.AsSpan(10, 4)));

        // 5. Continuous Bandwidth Measurement (0x0014 -> TPKT & FastPath frames -> 0x0429 and 0x0629 -> responseType 0x000B)
        Assert.IsTrue(ad.TryProcessRequestPdu([0x06, 0x00, 0x10, 0x00, 0x14, 0x00], nowTickMs: 5000, out _));
        Assert.IsTrue(ad.BandwidthMeasureStarted);
        ad.RecordInboundFrameBytes(1460);
        ad.RecordInboundFrameBytes(2048);
        Assert.AreEqual(3508u, ad.BandwidthMeasureByteCount);

        Assert.IsTrue(ad.TryProcessRequestPdu([0x06, 0x00, 0x11, 0x00, 0x29, 0x04], nowTickMs: 5050, out rsp));
        Assert.IsFalse(ad.BandwidthMeasureStarted);
        Assert.IsNotNull(rsp);
        Assert.AreEqual(RdpAutoDetect.BwResultsContinuous, BinaryPrimitives.ReadUInt16LittleEndian(rsp.AsSpan(4, 2)));
        Assert.AreEqual(50u, BinaryPrimitives.ReadUInt32LittleEndian(rsp.AsSpan(6, 4)));
        Assert.AreEqual(3508u, BinaryPrimitives.ReadUInt32LittleEndian(rsp.AsSpan(10, 4)));

        Assert.IsTrue(ad.TryProcessRequestPdu([0x06, 0x00, 0x12, 0x00, 0x14, 0x00], nowTickMs: 6000, out _));
        ad.RecordInboundFrameBytes(512);
        Assert.IsTrue(ad.TryProcessRequestPdu([0x06, 0x00, 0x13, 0x00, 0x29, 0x06], nowTickMs: 6010, out rsp));
        Assert.IsFalse(ad.BandwidthMeasureStarted);
        Assert.IsNotNull(rsp);
        Assert.AreEqual(RdpAutoDetect.BwResultsContinuous, BinaryPrimitives.ReadUInt16LittleEndian(rsp.AsSpan(4, 2)));
        Assert.AreEqual(10u, BinaryPrimitives.ReadUInt32LittleEndian(rsp.AsSpan(6, 4)));
        Assert.AreEqual(512u, BinaryPrimitives.ReadUInt32LittleEndian(rsp.AsSpan(10, 4)));

        // 6. Network Characteristics Result: 0x0840 (0x0E), 0x0880 (0x0E), 0x08C0 (0x12)
        byte[] net0840 = new byte[14];
        net0840[0] = 0x0E;
        net0840[1] = 0x00;
        BinaryPrimitives.WriteUInt16LittleEndian(net0840.AsSpan(2, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(net0840.AsSpan(4, 2), RdpAutoDetect.NetCharResultsBaseRttAvgRtt);
        BinaryPrimitives.WriteUInt32LittleEndian(net0840.AsSpan(6, 4), 2u);
        BinaryPrimitives.WriteUInt32LittleEndian(net0840.AsSpan(10, 4), 4u);
        Assert.IsTrue(ad.TryProcessRequestPdu(net0840, nowTickMs: 7000, out rsp));
        Assert.IsNull(rsp);
        Assert.AreEqual(2u, ad.DetectedBaseRttMs);
        Assert.AreEqual(4u, ad.DetectedAverageRttMs);
        Assert.AreEqual(2u, cbBaseRtt);
        Assert.AreEqual(4u, cbAvgRtt);

        byte[] net0880 = new byte[14];
        net0880[0] = 0x0E;
        net0880[1] = 0x00;
        BinaryPrimitives.WriteUInt16LittleEndian(net0880.AsSpan(2, 2), 2);
        BinaryPrimitives.WriteUInt16LittleEndian(net0880.AsSpan(4, 2), RdpAutoDetect.NetCharResultsBwAvgRtt);
        BinaryPrimitives.WriteUInt32LittleEndian(net0880.AsSpan(6, 4), 245_000u);
        BinaryPrimitives.WriteUInt32LittleEndian(net0880.AsSpan(10, 4), 1u);
        Assert.IsTrue(ad.TryProcessRequestPdu(net0880, nowTickMs: 7005, out _));
        Assert.AreEqual(245_000u, ad.DetectedBandwidthKbps);
        Assert.AreEqual(1u, ad.DetectedAverageRttMs);
        Assert.AreEqual(245_000u, cbBw);

        byte[] net08C0 = new byte[18];
        net08C0[0] = 0x12;
        net08C0[1] = 0x00;
        BinaryPrimitives.WriteUInt16LittleEndian(net08C0.AsSpan(2, 2), 3);
        BinaryPrimitives.WriteUInt16LittleEndian(net08C0.AsSpan(4, 2), RdpAutoDetect.NetCharResultsBaseRttBwAvgRtt);
        BinaryPrimitives.WriteUInt32LittleEndian(net08C0.AsSpan(6, 4), 1u);
        BinaryPrimitives.WriteUInt32LittleEndian(net08C0.AsSpan(10, 4), 512_000u);
        BinaryPrimitives.WriteUInt32LittleEndian(net08C0.AsSpan(14, 4), 3u);
        Assert.IsTrue(ad.TryProcessRequestPdu(net08C0, nowTickMs: 7010, out _));
        Assert.AreEqual(1u, ad.DetectedBaseRttMs);
        Assert.AreEqual(512_000u, ad.DetectedBandwidthKbps);
        Assert.AreEqual(3u, ad.DetectedAverageRttMs);

        // 7. SEC_AUTODETECT_RSP (0x2000) & NetCharSync (0x0018) + malformed headerLength rejection
        Assert.IsTrue(ad.TryProcessMessageChannelPayload(WrapBasicSec(RdpActivationAndPdu.SecAutodetectRsp, RdpAutoDetect.BuildRttMeasureResponse(1)), null, 7020, out _));
        Assert.IsTrue(ad.TryProcessMessageChannelPayload(WrapBasicSec(RdpActivationAndPdu.SecAutodetectRsp, RdpAutoDetect.BuildBandwidthMeasureResults(2, RdpAutoDetect.BwResultsConnectTime, 10, 4000)), null, 7021, out _));
        byte[] syncRsp = new byte[14];
        syncRsp[0] = 0x0E;
        syncRsp[1] = 0x01;
        BinaryPrimitives.WriteUInt16LittleEndian(syncRsp.AsSpan(4, 2), RdpAutoDetect.NetCharSyncResponseType);
        BinaryPrimitives.WriteUInt32LittleEndian(syncRsp.AsSpan(6, 4), 640_000u);
        BinaryPrimitives.WriteUInt32LittleEndian(syncRsp.AsSpan(10, 4), 2u);
        Assert.IsTrue(ad.TryProcessResponsePdu(syncRsp));
        Assert.AreEqual(640_000u, ad.DetectedBandwidthKbps);

        Assert.IsFalse(ad.TryProcessRequestPdu([0x08, 0x00, 0x01, 0x00, 0x01, 0x10, 0x00, 0x00], 7030, out _)); // Bad RTT headerLength
        Assert.IsFalse(ad.TryProcessRequestPdu([0x0E, 0x00, 0x01, 0x00, 0xC0, 0x08, 0, 0, 0, 0, 0, 0, 0, 0], 7031, out _)); // Bad 0x08C0 headerLength
    }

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

        // Exact X224_CC with 0 trailing bytes -> passes EnsureNoUnreadBytesBeforeTlsUpgrade()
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

        // X224_CC coalesced with 2 pre-read trailing bytes -> EnsureNoUnreadBytesBeforeTlsUpgrade() throws ProtocolViolation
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

    private sealed class NullFastPathSink : IFastPathUpdateSink
    {
        public void OnPointerHidden() { }
        public void OnPointerDefault() { }
        public void OnPointerPosition(int x, int y) { }
        public void OnPointerShape(DecodedPointerImage image) { }
        public void OnSurfaceFrameMarker(bool isBegin, uint frameId) { }
        public void OnSurfaceBits(in SurfaceBitsCommand command) { }
        public void OnLegacyBitmapUpdate(ReadOnlySpan<LegacyBitmapRectUpdate> rectangles) { }
    }

    private sealed class AsyncPipeStream : Stream
    {
        private readonly Channel<byte[]> _chunks = Channel.CreateUnbounded<byte[]>();
        private byte[] _current = [];
        private int _offset;

        public void Enqueue(byte[] data) => _chunks.Writer.TryWrite(data);
        public void Complete() => _chunks.Writer.TryComplete();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            while (_offset >= _current.Length)
            {
                if (!await _chunks.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
                    return 0;
                if (_chunks.Reader.TryRead(out byte[]? next) && next is { Length: > 0 })
                {
                    _current = next;
                    _offset = 0;
                    break;
                }
            }

            int take = Math.Min(buffer.Length, _current.Length - _offset);
            _current.AsMemory(_offset, take).CopyTo(buffer);
            _offset += take;
            return take;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static ReadOnlySpan<byte> ExtractClientGccUserDataBlocks(ReadOnlySpan<byte> gccReq)
    {
        // Skip Key (1 + 6 = 7 bytes) + connectPDU PER length + fixed 12-byte ConferenceCreateRequest+"Duca" header
        ReadOnlySpan<byte> s = gccReq[7..];
        Assert.IsTrue(BerPerCodec.TryReadPerLength(ref s, out _));
        s = s[12..]; // 0x00, 0x08, 0x00, 0x10, 0x00, 0x01, 0xC0, 0x00, 'D','u','c','a'
        Assert.IsTrue(BerPerCodec.TryReadPerLength(ref s, out ushort userDataLen));
        return s[..userDataLen];
    }

    private delegate void UserDataBlockVisitor(ushort blockType, ReadOnlySpan<byte> body);

    private static void WalkUserDataBlocks(ReadOnlySpan<byte> blocks, UserDataBlockVisitor visitor)
    {
        while (!blocks.IsEmpty)
        {
            Assert.IsGreaterThanOrEqualTo(4, blocks.Length);
            ushort type = BinaryPrimitives.ReadUInt16LittleEndian(blocks[0..2]);
            ushort len = BinaryPrimitives.ReadUInt16LittleEndian(blocks[2..4]);
            Assert.IsGreaterThanOrEqualTo(4, (int)len);
            Assert.IsLessThanOrEqualTo(blocks.Length, len);
            visitor(type, blocks.Slice(4, len - 4));
            blocks = blocks[len..];
        }
    }

    private static byte[] BuildServerGccResponse(uint earlyCaps, ushort ioChannelId, ReadOnlySpan<ushort> staticChannels, ushort messageChannelId)
    {
        var blocks = new ArrayBufferWriter<byte>(128);

        // SC_CORE (0x0C01, 16 bytes)
        Span<byte> scCore = blocks.GetSpan(16);
        scCore[..16].Clear();
        BinaryPrimitives.WriteUInt16LittleEndian(scCore[0..2], 0x0C01);
        BinaryPrimitives.WriteUInt16LittleEndian(scCore[2..4], 16);
        BinaryPrimitives.WriteUInt32LittleEndian(scCore[4..8], 0x00080004u);
        BinaryPrimitives.WriteUInt32LittleEndian(scCore[8..12], RdpNegotiationProtocols.ProtocolHybrid);
        BinaryPrimitives.WriteUInt32LittleEndian(scCore[12..16], earlyCaps);
        blocks.Advance(16);

        // SC_SECURITY (0x0C02, 12 bytes, no Standard RDP encryption)
        Span<byte> scSec = blocks.GetSpan(12);
        scSec[..12].Clear();
        BinaryPrimitives.WriteUInt16LittleEndian(scSec[0..2], 0x0C02);
        BinaryPrimitives.WriteUInt16LittleEndian(scSec[2..4], 12);
        blocks.Advance(12);

        // SC_NET (0x0C03)
        int netLen = 8 + staticChannels.Length * 2;
        if ((netLen & 3) != 0)
            netLen += 2;
        Span<byte> scNet = blocks.GetSpan(netLen);
        scNet[..netLen].Clear();
        BinaryPrimitives.WriteUInt16LittleEndian(scNet[0..2], 0x0C03);
        BinaryPrimitives.WriteUInt16LittleEndian(scNet[2..4], (ushort)netLen);
        BinaryPrimitives.WriteUInt16LittleEndian(scNet[4..6], ioChannelId);
        BinaryPrimitives.WriteUInt16LittleEndian(scNet[6..8], (ushort)staticChannels.Length);
        for (int i = 0; i < staticChannels.Length; i++)
            BinaryPrimitives.WriteUInt16LittleEndian(scNet.Slice(8 + i * 2, 2), staticChannels[i]);
        blocks.Advance(netLen);

        // SC_MCS_MSGCHANNEL (0x0C04, 6 bytes)
        if (messageChannelId != 0)
        {
            Span<byte> scMsg = blocks.GetSpan(6);
            BinaryPrimitives.WriteUInt16LittleEndian(scMsg[0..2], 0x0C04);
            BinaryPrimitives.WriteUInt16LittleEndian(scMsg[2..4], 6);
            BinaryPrimitives.WriteUInt16LittleEndian(scMsg[4..6], messageChannelId);
            blocks.Advance(6);
        }

        return WrapServerGccBlocks(blocks.WrittenSpan);
    }

    private static byte[] BuildServerGccResponseWithRawExtraBlock(ReadOnlySpan<byte> extraBlock)
    {
        var blocks = new ArrayBufferWriter<byte>(32);
        Span<byte> scCore = blocks.GetSpan(8);
        BinaryPrimitives.WriteUInt16LittleEndian(scCore[0..2], 0x0C01);
        BinaryPrimitives.WriteUInt16LittleEndian(scCore[2..4], 8);
        BinaryPrimitives.WriteUInt32LittleEndian(scCore[4..8], 0x00080004u);
        blocks.Advance(8);

        Span<byte> ext = blocks.GetSpan(extraBlock.Length);
        extraBlock.CopyTo(ext);
        blocks.Advance(extraBlock.Length);
        return WrapServerGccBlocks(blocks.WrittenSpan);
    }

    private static byte[] WrapServerGccBlocks(ReadOnlySpan<byte> serverBlocks)
    {
        var pdu = new ArrayBufferWriter<byte>(serverBlocks.Length + 32);
        Span<byte> choice = pdu.GetSpan(3);
        choice[0] = 0x14; // conferenceCreateResponse
        BinaryPrimitives.WriteUInt16BigEndian(choice[1..3], 0x79F3 - 1001); // nodeID (uint16 PER, base 1001)
        pdu.Advance(3);

        // tag (PER integer: length=1, value=1)
        Span<byte> tag = pdu.GetSpan(2);
        tag[0] = 0x01;
        tag[1] = 0x01;
        pdu.Advance(2);

        // result=0, numSets=1, userChoice=0xC0, keyLen=0, "McDn"
        ReadOnlySpan<byte> hdr = [0x00, 0x01, 0xC0, 0x00, (byte)'M', (byte)'c', (byte)'D', (byte)'n'];
        hdr.CopyTo(pdu.GetSpan(hdr.Length));
        pdu.Advance(hdr.Length);

        BerPerCodec.WritePerLength(pdu, serverBlocks.Length);
        serverBlocks.CopyTo(pdu.GetSpan(serverBlocks.Length));
        pdu.Advance(serverBlocks.Length);

        var outer = new ArrayBufferWriter<byte>(pdu.WrittenCount + 16);
        ReadOnlySpan<byte> oid = [0x00, 0x05, 0x00, 0x14, 0x7C, 0x00, 0x01];
        oid.CopyTo(outer.GetSpan(oid.Length));
        outer.Advance(oid.Length);
        BerPerCodec.WritePerLength(outer, pdu.WrittenCount);
        pdu.WrittenSpan.CopyTo(outer.GetSpan(pdu.WrittenCount));
        outer.Advance(pdu.WrittenCount);
        return outer.WrittenSpan.ToArray();
    }

    private static byte[] BuildMcsChannelJoinConfirmTpkt(ushort userChannelId, ushort channelId)
    {
        Span<byte> mcs = stackalloc byte[8];
        mcs[0] = (byte)(((byte)McsDomainPduType.ChannelJoinConfirm << 2) | 0x02);
        mcs[1] = 0x00; // rt-successful
        BinaryPrimitives.WriteUInt16BigEndian(mcs[2..4], (ushort)(userChannelId - 1001));
        BinaryPrimitives.WriteUInt16BigEndian(mcs[4..6], channelId);
        BinaryPrimitives.WriteUInt16BigEndian(mcs[6..8], channelId);
        return TpktFastPathFramer.WrapX224DataTpkt(mcs);
    }

    private static byte[] BuildMcsSendDataIndicationTpkt(ushort initiatorUserId, ushort channelId, ReadOnlySpan<byte> payload)
    {
        byte[] tpkt = McsSession.BuildSendDataRequestTpkt(initiatorUserId, channelId, payload);
        // Flip DomainMCSPDU choice from SendDataRequest (25 << 2) to SendDataIndication (26 << 2)
        tpkt[7] = (byte)((byte)McsDomainPduType.SendDataIndication << 2);
        return tpkt;
    }

    private static byte[] BuildMcsDisconnectProviderUltimatumTpkt(ushort reason)
    {
        byte choice = (byte)(((byte)McsDomainPduType.DisconnectProviderUltimatum << 2) | ((reason >> 1) & 0x01));
        byte second = (byte)((reason & 0x01) << 7);
        return TpktFastPathFramer.WrapX224DataTpkt([choice, second]);
    }

    private static byte[] WrapBasicSec(ushort secFlags, ReadOnlySpan<byte> body)
    {
        byte[] pkt = new byte[4 + body.Length];
        BinaryPrimitives.WriteUInt16LittleEndian(pkt.AsSpan(0, 2), secFlags);
        body.CopyTo(pkt.AsSpan(4));
        return pkt;
    }

    private static byte[] BuildMinimalDemandActivePdu(uint shareId, ushort width, ushort height)
    {
        ReadOnlySpan<byte> src = "RDP\0"u8;
        // Caps: General (24 bytes) + Bitmap (28 bytes) + Input (88 bytes) -> combinedCaps = 4 + 24 + 28 + 88 = 144
        byte[] caps = new byte[4 + 24 + 28 + 88];
        BinaryPrimitives.WriteUInt16LittleEndian(caps.AsSpan(0, 2), 3); // numberCapabilities = 3

        // General (0x0001, len=24)
        BinaryPrimitives.WriteUInt16LittleEndian(caps.AsSpan(4, 2), 0x0001);
        BinaryPrimitives.WriteUInt16LittleEndian(caps.AsSpan(6, 2), 24);

        // Bitmap (0x0002, len=28)
        int bm = 4 + 24;
        BinaryPrimitives.WriteUInt16LittleEndian(caps.AsSpan(bm, 2), 0x0002);
        BinaryPrimitives.WriteUInt16LittleEndian(caps.AsSpan(bm + 2, 2), 28);
        BinaryPrimitives.WriteUInt16LittleEndian(caps.AsSpan(bm + 4, 2), 32);
        BinaryPrimitives.WriteUInt16LittleEndian(caps.AsSpan(bm + 12, 2), width);
        BinaryPrimitives.WriteUInt16LittleEndian(caps.AsSpan(bm + 14, 2), height);

        // Input (0x000D, len=88)
        int inp = bm + 28;
        BinaryPrimitives.WriteUInt16LittleEndian(caps.AsSpan(inp, 2), 0x000D);
        BinaryPrimitives.WriteUInt16LittleEndian(caps.AsSpan(inp + 2, 2), 88);
        BinaryPrimitives.WriteUInt16LittleEndian(caps.AsSpan(inp + 4, 2), 0x01BD); // Scancodes, extended mouse, fast path, Unicode, relative and horizontal wheel

        int totalLen = 6 + 8 + src.Length + caps.Length + 4;
        byte[] pdu = new byte[totalLen];
        BinaryPrimitives.WriteUInt16LittleEndian(pdu.AsSpan(0, 2), (ushort)totalLen);
        BinaryPrimitives.WriteUInt16LittleEndian(pdu.AsSpan(2, 2), 0x0011); // PDUTYPE_DEMANDACTIVEPDU | TS_PROTOCOL_VERSION
        BinaryPrimitives.WriteUInt16LittleEndian(pdu.AsSpan(4, 2), 0x03EA);
        BinaryPrimitives.WriteUInt32LittleEndian(pdu.AsSpan(6, 4), shareId);
        BinaryPrimitives.WriteUInt16LittleEndian(pdu.AsSpan(10, 2), (ushort)src.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(pdu.AsSpan(12, 2), (ushort)caps.Length);
        src.CopyTo(pdu.AsSpan(14));
        caps.CopyTo(pdu.AsSpan(14 + src.Length));
        return pdu;
    }

    private static byte[] BuildServerShareDataPdu(uint shareId, byte pduType2, ReadOnlySpan<byte> body)
    {
        int totalLen = 18 + body.Length;
        byte[] pdu = new byte[totalLen];
        BinaryPrimitives.WriteUInt16LittleEndian(pdu.AsSpan(0, 2), (ushort)totalLen);
        BinaryPrimitives.WriteUInt16LittleEndian(pdu.AsSpan(2, 2), 0x0017); // PDUTYPE_DATAPDU | TS_PROTOCOL_VERSION
        BinaryPrimitives.WriteUInt16LittleEndian(pdu.AsSpan(4, 2), 0x03EA);
        BinaryPrimitives.WriteUInt32LittleEndian(pdu.AsSpan(6, 4), shareId);
        pdu[11] = 1; // STREAM_LOW
        BinaryPrimitives.WriteUInt16LittleEndian(pdu.AsSpan(12, 2), (ushort)(body.Length + 4));
        pdu[14] = pduType2;
        body.CopyTo(pdu.AsSpan(18));
        return pdu;
    }

    private static byte[] BuildDrdynvcCreateRequestTpkt(ushort userCh, ushort drdynvcCh, byte dvcId, string dvcName)
    {
        byte[] nameBytes = Encoding.ASCII.GetBytes(dvcName + "\0");
        byte[] dvcPdu = new byte[2 + nameBytes.Length];
        dvcPdu[0] = 0x10; // CmdCreate (0x01 << 4) | cbId=0 (1-byte ChannelId)
        dvcPdu[1] = dvcId;
        nameBytes.CopyTo(dvcPdu.AsSpan(2));
        return WrapStaticChannelSingleChunkTpkt(userCh, drdynvcCh, dvcPdu);
    }

    private static byte[] BuildDrdynvcZgfxUncompressedTpkt(ushort userCh, ushort drdynvcCh, byte dvcId, ReadOnlySpan<byte> rdpgfxPdu)
    {
        byte[] dvcPdu = new byte[4 + rdpgfxPdu.Length];
        dvcPdu[0] = 0x30; // CmdData (0x03 << 4) | cbId=0
        dvcPdu[1] = dvcId;
        dvcPdu[2] = 0xE0; // ZGFX SINGLE
        dvcPdu[3] = 0x00; // Uncompressed segment
        rdpgfxPdu.CopyTo(dvcPdu.AsSpan(4));
        return WrapStaticChannelSingleChunkTpkt(userCh, drdynvcCh, dvcPdu);
    }

    private static byte[] WrapStaticChannelSingleChunkTpkt(ushort userCh, ushort staticChannelId, ReadOnlySpan<byte> channelPayload)
    {
        byte[] vc = new byte[8 + channelPayload.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(vc.AsSpan(0, 4), (uint)channelPayload.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(vc.AsSpan(4, 4), StaticChannelMux.ChannelFlagFirst | StaticChannelMux.ChannelFlagLast);
        channelPayload.CopyTo(vc.AsSpan(8));
        return BuildMcsSendDataIndicationTpkt(userCh, staticChannelId, vc);
    }

    private static byte[] BuildRdpgfxCapsConfirmPdu(uint version, uint flags)
    {
        byte[] pdu = new byte[20];
        BinaryPrimitives.WriteUInt16LittleEndian(pdu.AsSpan(0, 2), 0x0013); // RDPGFX_CMDID_CAPSCONFIRM
        BinaryPrimitives.WriteUInt32LittleEndian(pdu.AsSpan(4, 4), 20u);
        BinaryPrimitives.WriteUInt32LittleEndian(pdu.AsSpan(8, 4), version);
        BinaryPrimitives.WriteUInt32LittleEndian(pdu.AsSpan(12, 4), 4u);
        BinaryPrimitives.WriteUInt32LittleEndian(pdu.AsSpan(16, 4), flags);
        return pdu;
    }

    private static byte[] BuildRdpgfxCapsResetPdu()
    {
        byte[] pdu = new byte[8];
        BinaryPrimitives.WriteUInt16LittleEndian(pdu.AsSpan(0, 2), 0x001B); // RDPGFX_CMDID_CAPSRESET
        BinaryPrimitives.WriteUInt32LittleEndian(pdu.AsSpan(4, 4), 8u);
        return pdu;
    }

    private static List<(ushort ChannelId, byte[] Payload)> ParseClientMcsSendDataRequests(ReadOnlySpan<byte> wire)
    {
        var list = new List<(ushort, byte[])>();
        while (!wire.IsEmpty)
        {
            Assert.IsTrue(TpktFastPathFramer.TryInspectFrame(wire, out FramedPduHeader hdr, out _, out _));
            Assert.AreEqual(FramedPduKind.Tpkt, hdr.Kind);
            ReadOnlySpan<byte> tpkt = wire[..hdr.TotalLength];
            wire = wire[hdr.TotalLength..];

            Assert.IsTrue(TpktFastPathFramer.TryUnwrapX224DataTpkt(tpkt, out ReadOnlySpan<byte> mcs));
            Assert.AreEqual(McsDomainPduType.SendDataRequest, (McsDomainPduType)(mcs[0] >> 2));
            ushort chId = BinaryPrimitives.ReadUInt16BigEndian(mcs[3..5]);
            ReadOnlySpan<byte> rest = mcs[6..];
            Assert.IsTrue(BerPerCodec.TryReadPerLength(ref rest, out ushort len));
            list.Add((chId, rest[..len].ToArray()));
        }
        return list;
    }
}

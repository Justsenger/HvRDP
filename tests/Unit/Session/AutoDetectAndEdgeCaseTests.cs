using System.Buffers.Binary;
using System.Threading.Channels;
using HvRDP.Protocol;
using HvRDP.Security;
using HvRDP.Transport;

namespace HvRDP.Tests;

/// <summary>
/// Tests session activation, auto-detection, dispatch, and disconnect reporting.
/// <list type="number">
/// <item>RDP8 Network Characteristics Auto-Detection across GCC, handshake, and steady state.</item>
/// <item><see cref="HvRdpSession.DesktopScaleModeChanged"/> and <see cref="HvRdpSession.GfxCapsConfirmed"/> lock-free Dispatcher delivery.</item>
/// <item>RDPGFX 8.0 <c>ThinClient &amp;&amp; enableAvc</c> gate and inner TLS pre-read residual-byte rejection.</item>
/// <item><c>SetErrorInfo(0x00010005)</c> + <c>MCS DisconnectProviderUltimatum</c> diagnostic propagation.</item>
/// </list>
/// </summary>
[TestClass]
public sealed partial class AutoDetectAndEdgeCaseTests
{
    private const ushort User = 1007, Io = 1003;
    private const uint Share = 0x103ea;
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);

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
        HvRDP.Transport.RdpHandshake.JoinMcsChannelAsync(transport, recvBuf, userChannelId: 1007, targetChannelId: 1008, CancellationToken.None).GetAwaiter().GetResult();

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
}

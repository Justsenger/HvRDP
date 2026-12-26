using HvRDP.Protocol;
using static HvRDP.Protocol.RdpAutoDetect;
using static HvRDP.Tests.ProtocolActivation.Packets;

namespace HvRDP.Tests.ProtocolActivation;

[TestClass]
public sealed class AutoDetectTests
{
    private static byte[] Request(ushort kind, int sequence = 1)
        => [6, 0, .. Le16(sequence), .. Le16(kind)];

    private static byte[] Payload(int size, ushort kind = BwPayloadRequestType, int sequence = 2)
        => [8, 0, .. Le16(sequence), .. Le16(kind), .. Le16(size), .. new byte[size]];

    private static void NoReply(RdpAutoDetect state, byte[] request, ulong tick)
    {
        Assert.IsTrue(state.TryProcessRequestPdu(request, tick, out var reply));
        Assert.IsNull(reply);
    }

    private static byte[] Reply(RdpAutoDetect state, byte[] request, ulong tick)
    {
        Assert.IsTrue(state.TryProcessRequestPdu(request, tick, out var reply));
        Assert.IsNotNull(reply);
        return reply;
    }

    [TestMethod]
    [DataRow(RttRequestConnectTime, RttRequestContinuous)]
    [DataRow(RttRequestContinuous, RttRequestConnectTime)]
    public void RttEchoWrapsWithoutResettingMeasurement(ushort first, ushort second)
    {
        var state = new RdpAutoDetect();
        NoReply(state, Request(BwStartContinuous, 65534), 200);
        state.RecordInboundFrameBytes(3);
        Assert.AreEqual("0601FFFF0000", Convert.ToHexString(Reply(state, Request(first, 65535), 201)));
        Assert.AreEqual("060100000000", Convert.ToHexString(Reply(state, Request(second, 0), 202)));
        Assert.IsTrue(state.BandwidthMeasureStarted);
        Assert.AreEqual(3u, state.BandwidthMeasureByteCount);
    }

    [TestMethod]
    [DataRow(0UL, 0UL, 0u)]
    [DataRow(100UL, 99UL, 0u)]
    [DataRow(100UL, 101UL, 1u)]
    [DataRow(1UL, 4294967296UL, uint.MaxValue)]
    [DataRow(1UL, 4294967297UL, uint.MaxValue)]
    [DataRow(ulong.MaxValue, ulong.MaxValue, 0u)]
    public void DurationClampsWithoutDividingOrWrapping(ulong start, ulong stop, uint ms)
    {
        var state = new RdpAutoDetect();
        NoReply(state, Request(BwStartContinuous, 65535), start);
        state.RecordInboundFrameBytes(1234);
        byte[] result = Reply(state, Request(BwStopContinuous, 0), stop);
        byte[] expected = [14, 1, 0, 0, .. Le16(BwResultsContinuous), .. Le32(ms), .. Le32(1234)];
        CollectionAssert.AreEqual(expected, result);
        Assert.IsFalse(state.BandwidthMeasureStarted);
        state.RecordInboundFrameBytes(500);
        Assert.AreEqual(1234u, state.BandwidthMeasureByteCount);
        Assert.AreEqual(0u, state.DetectedBandwidthKbps);
    }

    [TestMethod]
    [DataRow(BwStartContinuous, BwStartContinuous, true)]
    [DataRow(BwStartConnectTime, BwStartConnectTime, false)]
    [DataRow(BwStartTunnel, BwStartContinuous, true)]
    [DataRow(BwStartContinuous, BwStartConnectTime, false)]
    [DataRow(BwStartContinuous, BwStartTunnel, false)]
    public void LatestStartReplacesTimerCounterAndFrameAccounting(ushort oldMode, ushort newMode, bool countFrames)
    {
        var state = new RdpAutoDetect();
        NoReply(state, Request(oldMode, 1), 100);
        NoReply(state, Payload(7), 101);
        Assert.AreEqual(15u, state.BandwidthMeasureByteCount);
        NoReply(state, Request(newMode, 3), 200);
        Assert.AreEqual(0u, state.BandwidthMeasureByteCount);
        bool started = state.BandwidthMeasureStarted;
        state.RecordInboundFrameBytes(42);
        byte[] stop = newMode switch
        {
            BwStartConnectTime => Payload(0, BwStopConnectTime, 4),
            BwStartTunnel => Request(BwStopTunnel, 4),
            _ => Request(BwStopContinuous, 4)
        };
        byte[] result = Reply(state, stop, 203);
        Assert.AreEqual(3u, Dword(result, 6));
        Assert.AreEqual(countFrames ? 42u : 0u, Dword(result, 10), $"Frame accounting active after restart: {started}.");
        Assert.AreEqual(countFrames, started);
        Assert.IsFalse(state.BandwidthMeasureStarted);
    }

    [TestMethod]
    [DataRow(0, 0, 8u)]
    [DataRow(1, 0, 9u)]
    [DataRow(1992, 1992, 4000u)]
    [DataRow(16375, 1, 16392u)]
    [DataRow(65535, 65535, 131086u)]
    public void ConnectTimeCountsPayloadHeaderAndOnlyNonemptyStopPayload(int payload, int tail, uint bytes)
    {
        var state = new RdpAutoDetect();
        NoReply(state, Request(BwStartConnectTime), 10);
        state.RecordInboundFrameBytes(4096);
        NoReply(state, Payload(payload), 10);
        byte[] result = Reply(state, Payload(tail, BwStopConnectTime, 3), 10);
        Assert.AreEqual(BwResultsConnectTime, Word(result, 4));
        Assert.AreEqual(0u, Dword(result, 6));
        Assert.AreEqual(bytes, Dword(result, 10));
        Assert.AreEqual(bytes, state.BandwidthMeasureByteCount);
        Assert.IsFalse(state.BandwidthMeasureStarted);
    }

    [TestMethod]
    public void ReusedMaximumPayloadSaturatesAcrossFourGiBWithoutAllocatingFourGiB()
    {
        var state = new RdpAutoDetect();
        NoReply(state, Request(BwStartConnectTime), 7);
        byte[] packet = Payload(ushort.MaxValue);
        int whole = (int)(uint.MaxValue / (uint)packet.Length);
        for (int i = 0; i < whole; i++)
            NoReply(state, packet, 7);
        Assert.AreEqual((uint)((long)whole * packet.Length), state.BandwidthMeasureByteCount);
        NoReply(state, packet, 7);
        Assert.AreEqual(uint.MaxValue, state.BandwidthMeasureByteCount);
        byte[] reply = Reply(state, Payload(1, BwStopConnectTime), 7);
        Assert.AreEqual(uint.MaxValue, Dword(reply, 10));
        Assert.AreEqual(0u, Dword(reply, 6));
    }

    [TestMethod]
    [DataRow(int.MinValue, 4294967294u)]
    [DataRow(0, 4294967294u)]
    [DataRow(1, uint.MaxValue)]
    [DataRow(2, uint.MaxValue)]
    public void ContinuousFrameCounterIgnoresNonpositiveAndSaturates(int delta, uint expected)
    {
        var state = new RdpAutoDetect();
        NoReply(state, Request(BwStartContinuous), 0);
        state.RecordInboundFrameBytes(int.MaxValue);
        state.RecordInboundFrameBytes(int.MaxValue);
        state.RecordInboundFrameBytes(delta);
        Assert.AreEqual(expected, Dword(Reply(state, Request(BwStopContinuous), 1), 10));
    }

    [TestMethod]
    [DataRow("0600010014")]
    [DataRow("060101001400")]
    [DataRow("0800010014000000")]
    [DataRow("08000100020001")]
    [DataRow("0800010002000200FF")]
    [DataRow("060001002B00")]
    [DataRow("080001002B000100")]
    [DataRow("0800010029040000")]
    [DataRow("0E000100400801000000020000")]
    [DataRow("12000100C0080100000002000000030000")]
    public void InvalidRequestCannotChangeInFlightSample(string hex)
    {
        int updates = 0;
        var state = new RdpAutoDetect((_, _, _) => updates++);
        NoReply(state, Request(BwStartContinuous), 5);
        state.RecordInboundFrameBytes(55);
        Assert.IsFalse(state.TryProcessRequestPdu(Convert.FromHexString(hex), 12, out var reply));
        Assert.IsNull(reply);
        Assert.AreEqual(0, updates);
        Assert.IsTrue(state.BandwidthMeasureStarted);
        byte[] stop = Reply(state, Request(BwStopContinuous), 15);
        Assert.AreEqual(10u, Dword(stop, 6));
        Assert.AreEqual(55u, Dword(stop, 10));
    }

    [TestMethod]
    [DataRow("0601FFFF0000", true)]
    [DataRow("0600FFFF0000", false)]
    [DataRow("0E01010003000100000001000000", true)]
    [DataRow("0E0101000B000100000001000000", true)]
    [DataRow("0E010100030001000000010000", false)]
    [DataRow("0E010100180001000000010000", false)]
    [DataRow("06010100FFFF", false)]
    public void ResponsesValidateTypeAndLengthBeforePublishing(string hex, bool valid)
    {
        var state = new RdpAutoDetect((_, _, _) => Assert.Fail());
        Assert.AreEqual(valid, state.TryProcessResponsePdu(Convert.FromHexString(hex)));
    }

    [TestMethod]
    [DataRow(NetCharResultsBaseRttAvgRtt, 200u, 0u)]
    [DataRow(NetCharResultsBwAvgRtt, 0u, 10u)]
    [DataRow(NetCharSyncResponseType, 0u, 10u)]
    public void PartialMetricsPreserveUnspecifiedValueAndNotifyOnce(ushort kind, uint bandwidth, uint baseline)
    {
        var events = new List<(uint Bandwidth, uint Average, uint Base)>();
        var state = new RdpAutoDetect((bw, avg, min) => events.Add((bw, avg, min)));
        NoReply(state, [18, 0, 1, 0, .. Le16(NetCharResultsBaseRttBwAvgRtt),
            .. Le32(10), .. Le32(200), .. Le32(30)], 0);
        bool response = kind == NetCharSyncResponseType;
        byte[] partial = [14, (byte)(response ? 1 : 0), 2, 0, .. Le16(kind), .. Le32(0), .. Le32(uint.MaxValue)];
        if (response)
            Assert.IsTrue(state.TryProcessResponsePdu(partial));
        else
            NoReply(state, partial, 1);
        CollectionAssert.AreEqual(new[] { (200u, 30u, 10u), (bandwidth, uint.MaxValue, baseline) }, events);
        Assert.AreEqual(events[1], (state.DetectedBandwidthKbps, state.DetectedAverageRttMs, state.DetectedBaseRttMs));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void HeartbeatDuringSampleNeitherRepliesNorPublishesMetrics(bool encrypted)
    {
        var state = new RdpAutoDetect((_, _, _) => Assert.Fail());
        NoReply(state, Request(BwStartContinuous), 1);
        state.RecordInboundFrameBytes(12);
        byte[] packet = encrypted ? StandardLayer(true).WrapSlowPathPayload(SecurityHeader.SecHeartbeat, [1])
            : Header(SecurityHeader.SecHeartbeat, [1]);
        Assert.IsTrue(state.TryProcessMessageChannelPayload(packet,
            encrypted ? StandardLayer(false) : null, 3, out byte[]? reply));
        Assert.IsNull(reply);
        Assert.IsTrue(state.BandwidthMeasureStarted);
        Assert.AreEqual(12u, state.BandwidthMeasureByteCount);
    }

    [TestMethod]
    [DataRow("040001000100")]
    [DataRow("06000100FFFF")]
    [DataRow("0E000100800801000000020000")]
    public void UnsupportedOrShortMessageRequestDoesNotReply(string body)
    {
        byte[] packet = Header(SecurityHeader.SecAutodetectReq, Convert.FromHexString(body));
        var state = new RdpAutoDetect((_, _, _) => Assert.Fail());
        Assert.IsFalse(state.TryProcessMessageChannelPayload(packet, null, 1, out var reply));
        Assert.IsNull(reply);
    }

    [TestMethod]
    [DataRow("001000", false)]
    [DataRow("08100000", false)]
    [DataRow("08100000", true)]
    [DataRow("002000000601010000", false)]
    [DataRow("00200000060001000000", false)]
    public void MessageChannelRequiresCompleteEnvelopeAndMatchingDirection(string hex, bool security)
    {
        var state = new RdpAutoDetect();
        Assert.IsFalse(state.TryProcessMessageChannelPayload(Convert.FromHexString(hex),
            security ? StandardLayer(false) : null, 1, out var reply));
        Assert.IsNull(reply);
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(65535)]
    public void MessageReplyAndStandaloneBuildersAgreeOnSequenceAndFieldWidths(int sequence)
    {
        var state = new RdpAutoDetect();
        var rtt = Header(SecurityHeader.SecAutodetectReq, Request(RttRequestContinuous, sequence));
        Assert.IsTrue(state.TryProcessMessageChannelPayload(rtt, null, 99, out var actual));
        Assert.IsNotNull(actual);
        CollectionAssert.AreEqual(BuildRttMeasureResponse((ushort)sequence), actual);
        NoReply(state, Request(BwStartTunnel), 99);
        var bw = Reply(state, Request(BwStopTunnel, sequence), 200);
        CollectionAssert.AreEqual(BuildBandwidthMeasureResults((ushort)sequence, BwResultsContinuous, 101, 0), bw);
        Assert.IsTrue(state.TryProcessResponsePdu(bw));
    }

    [TestMethod]
    public void MetricsAreRetainedWhenNoListenerIsRegistered()
    {
        var state = new RdpAutoDetect();
        NoReply(state, [14, 0, 1, 0, .. Le16(NetCharResultsBwAvgRtt), .. Le32(1234), .. Le32(12)], 1);
        Assert.AreEqual((1234u, 12u, 0u), (state.DetectedBandwidthKbps, state.DetectedAverageRttMs, state.DetectedBaseRttMs));
    }
}

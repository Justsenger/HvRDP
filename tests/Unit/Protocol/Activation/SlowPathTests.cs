using HvRDP.Protocol;
using static HvRDP.Protocol.RdpActivationAndPdu;
using static HvRDP.Tests.ProtocolActivation.Packets;

namespace HvRDP.Tests.ProtocolActivation;

[TestClass]
public sealed class SlowPathTests
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void CompoundBatchKeepsOrderAndOffsetsAcrossFlowControl(bool encrypted)
    {
        byte[] marker = [0, 0x80, 0, 0, 0, 0, 0, 0];
        byte[] update = [1, 2, 3, 4, 5];
        byte[] request = [6, 0, 42, 0, 1, 0];
        byte[] plain = [.. BuildSynchronizeMcsPayload(Share, User), .. marker, .. BuildControlMcsPayload(Share, User, 4),
            .. Data(0x28, new byte[8]), .. Data(2, update), .. Data(0x32, request), .. Deactivate(), .. Demand(Share + 1)];
        byte[] batch = encrypted ? StandardLayer(true).WrapSlowPathPayload(0, plain) : plain;
        var results = new List<ParsedSlowPathPdu> { default };
        Assert.IsTrue(TryParseSlowPathIoPayloads(batch, false, encrypted ? StandardLayer(false) : null, out bool lic, results));
        Assert.IsFalse(lic);
        SlowPathDataPduKind[] expected = [
            SlowPathDataPduKind.Synchronize, SlowPathDataPduKind.Control, SlowPathDataPduKind.FontMap,
            SlowPathDataPduKind.Update, SlowPathDataPduKind.AutoDetectRequest, SlowPathDataPduKind.DeactivateAll,
            SlowPathDataPduKind.DemandActive];
        CollectionAssert.AreEqual(expected, results.Select(x => x.Kind).ToArray());
        CollectionAssert.AreEqual(update, results[3].UpdatePayload.ToArray());
        CollectionAssert.AreEqual(request, results[4].UpdatePayload.ToArray());
        Assert.AreEqual(Share + 1, results[6].DemandActive.ShareId);
    }

    [TestMethod]
    [DataRow("000000")]
    [DataRow("00800000000000")]
    [DataRow("03001700")]
    [DataRow("07001700EA03")]
    [DataRow("06001700EA03")]
    [DataRow("06001100EA03")]
    [DataRow("12001700EA03EA0301000001040002200000")]
    public void IncompleteOrUnsupportedControlDataLeavesNoDecodedPdu(string hex)
    {
        Assert.IsFalse(TryParseSlowPathIoPayload(Convert.FromHexString(hex), false, null, out bool lic, out var pdu));
        Assert.IsFalse(lic);
        Assert.AreEqual(default, pdu);
    }

    [TestMethod]
    [DataRow(SecAutodetectReq, false)]
    [DataRow(SecAutodetectRsp, false)]
    [DataRow(SecHeartbeat, false)]
    [DataRow(SecAutodetectReq, true)]
    [DataRow(SecAutodetectRsp, true)]
    [DataRow(SecHeartbeat, true)]
    public void BeforeActivationControlHeadersRouteExactlyOnce(ushort flags, bool encrypted)
    {
        byte[] body = flags switch
        {
            SecAutodetectReq => [6, 0, 1, 0, 1, 0],
            SecAutodetectRsp => [6, 1, 1, 0, 0, 0],
            _ => [0, 0xFF, 5, 5]
        };
        byte[] packet = encrypted ? StandardLayer(true).WrapSlowPathPayload(flags, body) : Header(flags, body);
        var list = new List<ParsedSlowPathPdu> { default };
        Assert.IsTrue(TryParseSlowPathIoPayloads(packet, true, encrypted ? StandardLayer(false) : null, out bool lic, list));
        Assert.IsFalse(lic);
        Assert.HasCount(flags == SecHeartbeat ? 0 : 1, list);
        if (flags == SecHeartbeat) return;
        Assert.AreEqual(flags == SecAutodetectReq ? SlowPathDataPduKind.AutoDetectRequest
            : SlowPathDataPduKind.AutoDetectResponse, list[0].Kind);
        CollectionAssert.AreEqual(body, list[0].UpdatePayload.ToArray());
    }

    [TestMethod]
    [DataRow(false, true)]
    [DataRow(false, false)]
    [DataRow(true, true)]
    [DataRow(true, false)]
    public void LicensingClassifierDistinguishesControlFlags(bool encrypted, bool license)
    {
        ushort flags = license ? SecLicensePkt : SecHeartbeat;
        byte[] body = license ? LicensePackets.Alert(7, 2) : [1, 2, 3, 4];
        byte[] packet = encrypted ? StandardLayer(true).WrapSlowPathPayload(flags, body) : Header(flags, body);
        Assert.AreEqual(license, IsLicensingPacket(packet, encrypted ? StandardLayer(false) : null));
        Assert.IsFalse(IsLicensingPacket(packet.AsSpan(0, 3), encrypted ? StandardLayer(false) : null));
    }

    [TestMethod]
    [DataRow(0u)]
    [DataRow(uint.MaxValue)]
    public async Task FrameAcknowledgementUsesReactivatedShareAndExactFrameId(uint frameId)
    {
        await using var link = new MemoryConnection([.. Indication(Demand(Share + 1)), .. Disconnect()]);
        Assert.IsFalse(await link.Router.ReceiveAsync(link).WaitAsync(TimeSpan.FromSeconds(5)));
        link.Run.Acknowledge(frameId);
        Assert.IsTrue(link.Run.Outbound.TryDequeue(out var item));
        Assert.AreEqual(Io, item.ChannelId);
        Assert.AreEqual(22, item.InlineLength);
        byte[] expected = BuildSurfaceFrameAcknowledgeMcsPayload(Share + 1, User, frameId);
        Assert.IsTrue(item.Inline[..item.InlineLength].SequenceEqual(expected));
        await link.Run.WriteChannelAsync(item, CancellationToken.None).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        var payload = SentBody(Frames(link.Output)[^1]);
        Assert.AreEqual(Share + 1, Dword(payload, 6));
        Assert.AreEqual(frameId, Dword(payload, 18));
        CollectionAssert.AreEqual(expected, payload);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void ResponseBuilderCarriesUnchangedMeasurementInClearOrEncryptedShare(bool encrypted)
    {
        byte[] rtt = RdpAutoDetect.BuildRttMeasureResponse(0xFFFF);
        byte[] payload = BuildAutoDetectResponseShareDataPayload(Share, User, rtt, encrypted ? StandardLayer(true) : null);
        Assert.IsTrue(TryParseSlowPathIoPayload(payload, false, encrypted ? StandardLayer(false) : null,
            out bool lic, out var reply));
        Assert.IsFalse(lic);
        Assert.AreEqual(SlowPathDataPduKind.AutoDetectResponse, reply.Kind);
        CollectionAssert.AreEqual(rtt, reply.UpdatePayload.ToArray());
    }
}

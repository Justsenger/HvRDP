using HvRDP.Protocol;
using static HvRDP.Protocol.RdpAutoDetect;
using static HvRDP.Tests.ProtocolActivation.Packets;

namespace HvRDP.Tests.ProtocolActivation;

[TestClass]
public sealed class AutoDetectRoutingTests
{
    [TestMethod]
    [DataRow(true, false, false)]
    [DataRow(false, false, false)]
    [DataRow(true, true, false)]
    [DataRow(false, true, true)]
    [DataRow(true, false, true)]
    [DataRow(false, false, true)]
    public async Task AlternatingChannelsShareOneSampleAndReturnOnMessageChannel(
        bool messageFirst, bool activating, bool encrypted)
    {
        var server = encrypted ? StandardLayer(true) : null;
        byte[] Frame(bool message, byte[] request)
        {
            if (message)
            {
                byte[] packet = server?.WrapSlowPathPayload(SecurityHeader.SecAutodetectReq, request)
                    ?? Header(SecurityHeader.SecAutodetectReq, request);
                return Indication(packet, Message);
            }
            var data = Data(RdpActivationAndPdu.PduType2AutodetectRequest, request);
            return Indication(server?.WrapSlowPathPayload(0, data) ?? data);
        }

        byte[] input = [
            .. Frame(messageFirst, [6, 0, 0xFD, 0xFF, .. Le16(BwStartConnectTime)]),
            .. Frame(!messageFirst, [8, 0, 0xFE, 0xFF, .. Le16(BwPayloadRequestType), 3, 0, 1, 2, 3]),
            .. Frame(messageFirst, [6, 0, 0xFF, 0xFF, .. Le16(RttRequestConnectTime)]),
            .. Frame(!messageFirst, [8, 0, 0, 0, .. Le16(BwStopConnectTime), 1, 0, 42]),
            .. Frame(messageFirst, [18, 0, 1, 0, .. Le16(NetCharResultsBaseRttBwAvgRtt),
                .. Le32(7), .. Le32(18000), .. Le32(13)]),
            .. (activating ? Indication(server?.WrapSlowPathPayload(0, Demand()) ?? Demand()) : Disconnect())];
        await using var link = new MemoryConnection(input, message: Message);
        link.Run.Security = encrypted ? StandardLayer(false) : null;
        if (activating)
        {
            var demand = await link.Router.WaitForDemandActiveAsync(link, CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(5));
            Assert.AreEqual(Share, demand.ShareId);
        }
        else
            Assert.IsFalse(await link.Router.ReceiveAsync(link).WaitAsync(TimeSpan.FromSeconds(5)));

        byte[] ResponseBody(byte[] frame)
        {
            ReadOnlySpan<byte> payload = SentBody(frame, Message);
            if (server is null)
            {
                Assert.AreEqual((uint)SecurityHeader.SecAutodetectRsp, Dword(payload));
                return payload[4..].ToArray();
            }
            Assert.IsTrue(server.TryUnwrapSlowPathPayload(ref payload, true, out var flags));
            Assert.AreNotEqual(0, flags & SecurityHeader.SecAutodetectRsp);
            Assert.AreNotEqual(0, flags & SecurityHeader.SecEncrypt);
            return payload.ToArray();
        }

        var sent = Frames(link.Output);
        Assert.HasCount(2, sent);
        Assert.AreEqual("0601FFFF0000", Convert.ToHexString(ResponseBody(sent[0])));
        byte[] results = ResponseBody(sent[1]);
        Assert.HasCount(14, results);
        Assert.AreEqual("0E0100000300", Convert.ToHexString(results.AsSpan(0, 6)));
        Assert.AreEqual(20u, Dword(results, 10));
        Assert.AreEqual((18000u, 13u, 7u), (link.Session.DetectedBandwidthKbps,
            link.Session.DetectedAverageRttMs, link.Session.DetectedBaseRttMs));
    }

    [TestMethod]
    [DataRow("before")]
    [DataRow("active")]
    [DataRow("replaced")]
    public async Task WithoutMessageChannelFallbackUsesCurrentShareOnceKnown(string phase)
    {
        const uint next = 0xABBACAFE;
        byte[] request = [6, 0, 0xAA, 0x55, .. Le16(RttRequestContinuous)];
        byte[] prefix = phase == "replaced" ? Indication([.. Deactivate(), .. Demand(next)]) : [];
        uint share = phase == "replaced" ? next : Share;
        byte[] wire = [.. prefix, .. Indication(Data(0x32, request, share)),
            .. (phase == "before" ? Indication(Demand()) : Disconnect())];
        await using var link = new MemoryConnection(wire);
        if (phase == "before")
        {
            link.Run.ShareId = 0;
            var demand = await link.Router.WaitForDemandActiveAsync(link, CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(5));
            Assert.AreEqual(Share, demand.ShareId);
        }
        else
            Assert.IsFalse(await link.Router.ReceiveAsync(link).WaitAsync(TimeSpan.FromSeconds(5)));

        var frames = Frames(link.Output);
        Assert.HasCount(phase == "replaced" ? 6 : 1, frames);
        byte[] response = SentBody(frames[^1]);
        if (phase == "before")
        {
            Assert.AreEqual((uint)SecurityHeader.SecAutodetectRsp, Dword(response));
            Assert.AreEqual("0601AA550000", Convert.ToHexString(response.AsSpan(4)));
        }
        else
        {
            Assert.AreEqual(share, Dword(response, 6));
            Assert.AreEqual((byte)0x33, response[14]);
            Assert.AreEqual("0601AA550000", Convert.ToHexString(response.AsSpan(18)));
        }
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task SyncResponseDoesNotGenerateAReply(bool viaMessage)
    {
        byte[] sync = [14, 1, 42, 0, .. Le16(NetCharSyncResponseType), .. Le32(uint.MaxValue), .. Le32(99)];
        byte[] response = viaMessage ? Indication(Header(SecurityHeader.SecAutodetectRsp, sync), Message)
            : Indication(Data(0x33, sync));
        await using var link = new MemoryConnection([.. response, .. Disconnect()], message: Message);
        Assert.IsFalse(await link.Router.ReceiveAsync(link).WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.AreEqual(uint.MaxValue, link.Session.DetectedBandwidthKbps);
        Assert.AreEqual(99u, link.Session.DetectedAverageRttMs);
        Assert.AreEqual(0L, link.Output.Length);
    }
}

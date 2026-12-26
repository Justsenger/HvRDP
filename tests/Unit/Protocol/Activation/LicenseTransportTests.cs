using HvRDP.Protocol;
using static HvRDP.Protocol.RdpClientLicensing;
using static HvRDP.Tests.ProtocolActivation.LicensePackets;
using static HvRDP.Tests.ProtocolActivation.Packets;

namespace HvRDP.Tests.ProtocolActivation;

[TestClass]
public sealed class LicenseTransportTests
{
    // Path positions are request, optional challenge and final response. P = plain, E = encrypted.
    [TestMethod]
    [DataRow(MsgNewLicense, false, "PPP")]
    [DataRow(MsgUpgradeLicense, false, "EEE")]
    [DataRow(MsgNewLicense, true, "PPP")]
    [DataRow(MsgUpgradeLicense, true, "EEE")]
    [DataRow(MsgNewLicense, true, "PEE")]
    [DataRow(MsgUpgradeLicense, true, "EPE")]
    [DataRow(MsgNewLicense, true, "EEP")]
    [DataRow(MsgErrorAlert, true, "PEP")]
    [DataRow(MsgErrorAlert, false, "PEE")]
    public void ServerMessagesSurviveClearAndEncryptedEnvelopes(byte final, bool challenge, string path)
    {
        var server = StandardLayer(true);
        var receiver = path.Contains('E') ? StandardLayer(false) : null;
        var client = Client();

        byte[] Unwrap(byte[] packet, int index)
        {
            byte[] wrapped = Envelope(packet, path[index] == 'E' ? server : null);
            Assert.IsTrue(RdpActivationAndPdu.TryParseSlowPathIoPayload(wrapped, true, receiver,
                out bool licensing, out var parsed));
            Assert.IsTrue(licensing);
            Assert.AreEqual(SlowPathDataPduKind.Licensing, parsed.Kind);
            CollectionAssert.AreEqual(packet, parsed.UpdatePayload.ToArray());
            return parsed.UpdatePayload.ToArray();
        }

        ExpectResponse(client, Unwrap(Request(), 0), MsgNewLicenseRequest);
        if (challenge)
        {
            var reply = ExpectResponse(client, Unwrap(Challenge(client), 1), MsgPlatformChallengeResponse);
            Assert.AreEqual(BbEncryptedDataBlob, Word(reply, 4));
            int dataLength = Word(reply, 6);
            byte[] clear = TransformRc4WithLicenseKey(client.LicensingEncryptionKey, reply.AsSpan(8, dataLength));
            Assert.AreEqual(PlatformChallengeResponseVersion, Word(clear));
            Assert.AreEqual(OtherPlatformChallengeType, Word(clear, 2));
            Assert.AreEqual(LicenseDetailDetail, Word(clear, 4));
            Assert.AreEqual((ushort)6, Word(clear, 6));
            Assert.IsTrue(clear.AsSpan(8).SequenceEqual("CHECK\0"u8));
            int hardware = 8 + dataLength;
            Assert.AreEqual(BbEncryptedDataBlob, Word(reply, hardware));
            Assert.AreEqual((ushort)20, Word(reply, hardware + 2));
            byte[] id = TransformRc4WithLicenseKey(client.LicensingEncryptionKey, reply.AsSpan(hardware + 4, 20));
            Assert.IsTrue(client.HardwareId.SequenceEqual(id));
            byte[] expected = new byte[16];
            ComputeLicenseMac(client.MacSaltKey, [.. clear, .. id], expected);
            CollectionAssert.AreEqual(expected, reply[(hardware + 24)..]);
        }

        byte[] end = final == MsgErrorAlert ? Alert(StatusValidClient, StNoTransition)
            : Authenticated(client, final, GrantBody());
        ExpectDone(client, Unwrap(end, 2));
    }

    [TestMethod]
    [DataRow(false, false, false)]
    [DataRow(false, true, false)]
    [DataRow(true, false, true)]
    [DataRow(true, true, true)]
    [DataRow(true, true, false)]
    public async Task RouterRepliesOnceThenTransitionsToDemand(bool encrypted, bool inline, bool clearRequest)
    {
        var server = encrypted ? StandardLayer(true) : null;
        byte[] request = Envelope(Request(inline), clearRequest ? null : server);
        byte[] alert = Envelope(Alert(StatusValidClient, StNoTransition), server);
        byte[] demand = server?.WrapSlowPathPayload(0, Demand()) ?? Demand();
        await using var link = new MemoryConnection([.. Indication(request), .. Indication(alert), .. Indication(demand)]);
        link.Run.Security = encrypted ? StandardLayer(false) : null;
        var active = await link.Router.WaitForDemandActiveAsync(link, CancellationToken.None,
            inline ? ReadOnlyMemory<byte>.Empty : Certificate).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(Share, active.ShareId);

        var sent = Frames(link.Output);
        Assert.HasCount(1, sent);
        ReadOnlySpan<byte> reply = SentBody(sent[0]);
        if (server is not null)
        {
            Assert.IsTrue(server.TryUnwrapSlowPathPayload(ref reply, true, out ushort flags));
            const int required = SecurityHeader.SecLicensePkt | SecurityHeader.SecLicenseEncryptCs | SecurityHeader.SecEncrypt;
            Assert.AreEqual(required, flags & required);
        }
        else
        {
            Assert.AreEqual((uint)SecurityHeader.SecLicensePkt, Dword(reply));
            reply = reply[4..];
        }
        Assert.AreEqual(MsgNewLicenseRequest, reply[0]);
        Assert.AreEqual(reply.Length, (int)Word(reply, 2));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task TerminalAlertStopsBeforeQueuedDemand(bool encrypted)
    {
        var server = encrypted ? StandardLayer(true) : null;
        var alert = Envelope(Alert(8, StTotalAbort), server);
        var demand = server?.WrapSlowPathPayload(0, Demand()) ?? Demand();
        await using var link = new MemoryConnection([.. Indication(alert), .. Indication(demand)]);
        link.Run.Security = encrypted ? StandardLayer(false) : null;
        var ex = await Assert.ThrowsExactlyAsync<HvRdpProtocolException>(
            () => link.Router.WaitForDemandActiveAsync(link, CancellationToken.None)).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(HvRdpErrorCode.SecurityLayerFailed, ex.ErrorCode);
        Assert.AreEqual(0L, link.Output.Length);
        Assert.AreEqual(Indication(demand).Length, link.Run.Reader.UnreadByteCount);
    }
}

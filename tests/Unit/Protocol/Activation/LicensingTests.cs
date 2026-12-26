using System.Buffers.Binary;
using System.Text;
using HvRDP.Protocol;
using static HvRDP.Protocol.RdpClientLicensing;
using static HvRDP.Tests.ProtocolActivation.LicensePackets;
using static HvRDP.Tests.ProtocolActivation.Packets;

namespace HvRDP.Tests.ProtocolActivation;

[TestClass]
public sealed class LicensingTests
{
    [TestMethod]
    [DataRow("01020400", true)]
    [DataRow("02830400", true)]
    [DataRow("03030400", true)]
    [DataRow("04820400", true)]
    [DataRow("FF031000070000000200000004000000", true)]
    [DataRow("13030400", false)]
    [DataRow("15030400", false)]
    [DataRow("FF0304", false)]
    [DataRow("FF010400", false)]
    [DataRow("FF840400", false)]
    [DataRow("FF030300", false)]
    [DataRow("FF030500", false)]
    public void PreambleSeparatesVersionDirectionAndDeclaredLength(string hex, bool valid)
    {
        byte[] packet = Convert.FromHexString(hex);
        Assert.AreEqual(valid, LicensePreamble.IsValidServerLicensingPreamble(packet));
        Assert.AreEqual(valid, RdpClientLicensing.IsValidServerLicensingPreamble(packet));
    }

    [TestMethod]
    [DataRow(false, 0, false)]
    [DataRow(true, 1, false)]
    [DataRow(true, 1, true)]
    [DataRow(false, 256, false)]
    public void NewRequestSelectsCertificateAndEncodesNames(bool inline, int scopes, bool any)
    {
        var client = Client(fallback: !inline);
        byte[] reply = ExpectResponse(client, Request(inline, scopes, any), MsgNewLicenseRequest);
        Assert.AreEqual(KeyExchangeAlgRsa, Dword(reply, 4));
        Assert.AreEqual(PlatformIdWinNtPost52Microsoft, Dword(reply, 8));
        Assert.AreEqual(BbRandomBlob, Word(reply, 44));
        Assert.AreEqual((ushort)(256 + 8), Word(reply, 46));
        int user = 48 + Word(reply, 46);
        Assert.IsTrue(reply.AsSpan(user - 8, 8).SequenceEqual(new byte[8]));
        Assert.AreEqual(BbClientUserNameBlob, Word(reply, user));
        int userLength = Word(reply, user + 2);
        Assert.AreEqual("sample\0", Encoding.ASCII.GetString(reply, user + 4, userLength));
        int machine = user + 4 + userLength;
        Assert.AreEqual(BbClientMachineNameBlob, Word(reply, machine));
        Assert.AreEqual("TEST-HOST\0", Encoding.ASCII.GetString(reply, machine + 4, Word(reply, machine + 2)));
        Assert.AreEqual(reply.Length, machine + 4 + Word(reply, machine + 2));
    }

    [TestMethod]
    [DataRow(31, "random")]
    [DataRow(39, "company length")]
    [DataRow(43, "company")]
    [DataRow(47, "product length")]
    [DataRow(51, "product")]
    [DataRow(55, "key list header")]
    [DataRow(59, "key list data")]
    [DataRow(63, "certificate header")]
    [DataRow(67, "scope count")]
    [DataRow(71, "scope header")]
    [DataRow(75, "scope data")]
    public void TruncatedRequestFieldLeavesInitialPhase(int size, string field)
    {
        var client = Client();
        byte[] request = Request();
        byte[] partial = License(MsgLicenseRequest, request[4..(4 + size)]);
        Assert.IsTrue(LicensePreamble.IsValidServerLicensingPreamble(partial), field);
        ExpectRejected(client, partial);
        ExpectResponse(client, request, MsgNewLicenseRequest);
    }

    [TestMethod]
    [DataRow(36, 0u)]
    [DataRow(36, 3u)]
    [DataRow(36, 65536u)]
    [DataRow(44, 0u)]
    [DataRow(44, 3u)]
    [DataRow(44, 65536u)]
    [DataRow(56, 0u)]
    [DataRow(64, 2u)]
    public void InconsistentRequestFieldDoesNotCommitPhase(int fieldOffset, uint value)
    {
        var client = Client();
        byte[] packet = Request();
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(4 + fieldOffset), value);
        ExpectRejected(client, packet);
        ExpectResponse(client, Request(), MsgNewLicenseRequest);
    }

    [TestMethod]
    [DataRow(52, 1)]
    [DataRow(54, 3)]
    [DataRow(54, 5)]
    [DataRow(60, 1)]
    [DataRow(68, 1)]
    public void RequestChecksTypedBlobsBeforeAdvancing(int offset, int value)
    {
        var client = Client();
        byte[] packet = Request(inline: offset == 60);
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(4 + offset), (ushort)value);
        ExpectRejected(client, packet);
        ExpectResponse(client, Request(), MsgNewLicenseRequest);
    }

    [TestMethod]
    public void ScopeCountBeyondLocalLimitIsRejectedWithAllEntriesPresent()
    {
        var client = Client();
        ExpectRejected(client, Request(scopes: 257));
        ExpectResponse(client, Request(scopes: 256), MsgNewLicenseRequest);
    }

    [TestMethod]
    public void NoCertificateSourceRequiresAnotherRequestWithInlineCertificate()
    {
        var client = Client(fallback: false);
        ExpectRejected(client, Request());
        ExpectResponse(client, Request(inline: true), MsgNewLicenseRequest);
    }

    [TestMethod]
    [DataRow(MsgPlatformChallenge)]
    [DataRow(MsgNewLicense)]
    [DataRow(MsgUpgradeLicense)]
    public void LaterMessagesCannotStartAHandshake(byte type)
    {
        var client = Client();
        ExpectRejected(client, License(type, new byte[32]));
        ExpectResponse(client, Request(), MsgNewLicenseRequest);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void SecondRequestDuringExchangeKeepsLatestResponseForResend(bool challenged)
    {
        var client = Client();
        byte[] expected = ExpectResponse(client, Request(), MsgNewLicenseRequest).ToArray();
        if (challenged)
        {
            expected = ExpectResponse(client, Challenge(client), MsgPlatformChallengeResponse).ToArray();
            ExpectRejected(client, Challenge(client));
        }
        ExpectRejected(client, Request());
        byte[] replay = ExpectResponse(client, Alert(6, StResendLastMessage), expected[0]);
        CollectionAssert.AreEqual(expected, replay);
        ExpectDone(client, Authenticated(client, MsgNewLicense, GrantBody()));
    }

    [TestMethod]
    [DataRow("new-request")]
    [DataRow("challenge")]
    [DataRow("complete")]
    public void ResetClearsCachedResponseAndAcceptsFreshRequest(string phase)
    {
        var client = Client();
        ExpectResponse(client, Request(), MsgNewLicenseRequest);
        if (phase == "challenge") ExpectResponse(client, Challenge(client), MsgPlatformChallengeResponse);
        if (phase == "complete") ExpectDone(client, Authenticated(client, MsgUpgradeLicense, GrantBody()));
        foreach (uint action in new[] { StResetPhaseToStart, StResendLastMessage })
        {
            Assert.IsTrue(client.TryProcessServerPacket(Alert(6, action), out var packet, out bool done));
            Assert.IsFalse(done);
            Assert.IsFalse(client.IsCompleted);
            Assert.IsNull(packet);
        }
        ExpectResponse(client, Request(), MsgNewLicenseRequest);
    }

    [TestMethod]
    [DataRow(8u, StTotalAbort)]
    [DataRow(6u, 0u)]
    [DataRow(6u, uint.MaxValue)]
    public void AbortIsTerminalEvenAfterARequest(uint code, uint transition)
    {
        var client = Client();
        ExpectResponse(client, Request(), MsgNewLicenseRequest);
        ExpectRejected(client, Alert(code, transition));
        ExpectRejected(client, Alert(6, StResetPhaseToStart));
        ExpectRejected(client, Alert(StatusValidClient, StNoTransition));
        ExpectRejected(client, Request());
    }

    [TestMethod]
    [DataRow(StatusValidClient, 0u)]
    [DataRow(StatusValidClient, StNoTransition)]
    [DataRow(6u, StNoTransition)]
    public void CompletionAlertAllowsANewExchange(uint code, uint transition)
    {
        var client = Client();
        ExpectDone(client, Alert(code, transition));
        ExpectResponse(client, Request(), MsgNewLicenseRequest);
    }

    [TestMethod]
    [DataRow(7)]
    [DataRow(11)]
    [DataRow(12)]
    public void TruncatedAlertCannotEndExchange(int size)
    {
        byte[] body = [.. Le32(StatusValidClient), .. Le32(StNoTransition), .. Blob(BbErrorBlob, [1])];
        var client = Client();
        ExpectRejected(client, License(MsgErrorAlert, body[..size]));
        ExpectDone(client, License(MsgErrorAlert, body));
    }

    [TestMethod]
    [DataRow(MsgPlatformChallenge, true)]
    [DataRow(MsgPlatformChallenge, false)]
    [DataRow(MsgNewLicense, true)]
    [DataRow(MsgNewLicense, false)]
    [DataRow(MsgUpgradeLicense, true)]
    [DataRow(MsgUpgradeLicense, false)]
    public void MissingOrMismatchedAuthenticatorDoesNotAdvance(byte type, bool truncated)
    {
        var client = Client();
        ExpectResponse(client, Request(), MsgNewLicenseRequest);
        byte[] original = type == MsgPlatformChallenge ? Challenge(client) : Authenticated(client, type, GrantBody());
        byte[] invalid = truncated ? License(type, original[4..^1]) : original.ToArray();
        if (!truncated) invalid[^1] ^= 1;
        ExpectRejected(client, invalid);
        if (type == MsgPlatformChallenge)
            ExpectResponse(client, original, MsgPlatformChallengeResponse);
        else
            ExpectDone(client, original);
    }

    [TestMethod]
    [DataRow(7)]
    [DataRow(11)]
    [DataRow(15)]
    [DataRow(19)]
    [DataRow(23)]
    [DataRow(27)]
    [DataRow(31)]
    [DataRow(35)]
    public void GrantValidatesEachInnerLengthAndValueEvenWithValidAuthenticator(int size)
    {
        var client = Client();
        ExpectResponse(client, Request(), MsgNewLicenseRequest);
        byte[] grant = GrantBody();
        ExpectRejected(client, Authenticated(client, MsgNewLicense, grant[..size]));
        ExpectDone(client, Authenticated(client, MsgNewLicense, grant));
    }

    [TestMethod]
    [DataRow(65479, true)]
    [DataRow(65480, false)]
    public void ChallengeResponseAccountsForBothBlobsAndAuthenticator(int size, bool fits)
    {
        var client = Client();
        ExpectResponse(client, Request(), MsgNewLicenseRequest);
        byte[] challenge = Authenticated(client, MsgPlatformChallenge, new byte[size]);
        if (fits)
        {
            byte[] response = ExpectResponse(client, challenge, MsgPlatformChallengeResponse);
            Assert.HasCount(ushort.MaxValue, response);
            Assert.AreEqual((ushort)(size + 8), Word(response, 6));
        }
        else
        {
            ExpectRejected(client, challenge);
            ExpectResponse(client, Challenge(client), MsgPlatformChallengeResponse);
        }
    }

    [TestMethod]
    public void DeterministicFixtureOwnsItsInputBuffers()
    {
        byte[] random = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();
        byte[] premaster = Enumerable.Range(81, 48).Select(i => (byte)i).ToArray();
        var client = new RdpClientLicensing(Certificate, "host", "sample", random, premaster);
        var reference = new RdpClientLicensing(Certificate, "host", "sample", random, premaster);
        byte[] expected = ExpectResponse(reference, Request(), MsgNewLicenseRequest);
        Array.Clear(random);
        Array.Clear(premaster);
        byte[] actual = ExpectResponse(client, Request(), MsgNewLicenseRequest);
        CollectionAssert.AreEqual(expected, actual);
        Assert.IsTrue(reference.HardwareId.SequenceEqual(client.HardwareId));
        Assert.IsTrue(reference.LicensingEncryptionKey.SequenceEqual(client.LicensingEncryptionKey));
    }

    [TestMethod]
    [DataRow("ab\u0001cd", "user\u007F1", "abcd", "user1")]
    [DataRow("\u0100", "\u0101", "HVRDP", "username")]
    [DataRow("  ", "  ", "HVRDP", "username")]
    public void LicenseNamesAreAsciiWithSingleTerminator(string host, string user, string expectedHost, string expectedUser)
    {
        var client = new RdpClientLicensing(Certificate, host, user);
        var packet = ExpectResponse(client, Request(), MsgNewLicenseRequest);
        int offset = 48 + Word(packet, 46);
        byte[] expected = [
            .. Blob(BbClientUserNameBlob, Encoding.ASCII.GetBytes(expectedUser + "\0")),
            .. Blob(BbClientMachineNameBlob, Encoding.ASCII.GetBytes(expectedHost + "\0"))];
        CollectionAssert.AreEqual(expected, packet[offset..]);
    }

    [TestMethod]
    [DataRow(31, 63)]
    [DataRow(32, 64)]
    public void LongNamesStayInSeparateBoundedFields(int hostLength, int userLength)
    {
        var client = new RdpClientLicensing(Certificate, new string('H', hostLength), new string('U', userLength));
        byte[] packet = ExpectResponse(client, Request(), MsgNewLicenseRequest);
        int user = 48 + Word(packet, 46);
        int host = user + 4 + Word(packet, user + 2);
        Assert.AreEqual((ushort)64, Word(packet, user + 2));
        Assert.AreEqual((ushort)32, Word(packet, host + 2));
        Assert.AreEqual((byte)0, packet[host - 1]);
        Assert.AreEqual((byte)0, packet[^1]);
        Assert.AreEqual(host + 36, packet.Length);
    }

    [TestMethod]
    [DataRow(MsgPlatformChallenge, 23)]
    [DataRow(MsgNewLicense, 19)]
    [DataRow(MsgUpgradeLicense, 19)]
    public void ShortProtectedBodyFailsInExpectedPhase(byte type, int size)
    {
        var client = Client();
        ExpectResponse(client, Request(), MsgNewLicenseRequest);
        ExpectRejected(client, License(type, new byte[size]));
        ExpectResponse(client, Challenge(client), MsgPlatformChallengeResponse);
        ExpectDone(client, Authenticated(client, MsgNewLicense, GrantBody()));
    }

    [TestMethod]
    [DataRow(MsgPlatformChallenge, 10)]
    [DataRow(MsgNewLicense, 6)]
    [DataRow(MsgUpgradeLicense, 6)]
    public void BlobCannotExceedAvailableProtectedBody(byte type, int offset)
    {
        var client = Client();
        ExpectResponse(client, Request(), MsgNewLicenseRequest);
        byte[] packet = type == MsgPlatformChallenge ? Challenge(client) : Authenticated(client, type, GrantBody());
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(offset), ushort.MaxValue);
        ExpectRejected(client, packet);
        ExpectDone(client, Authenticated(client, MsgUpgradeLicense, GrantBody()));
    }
}

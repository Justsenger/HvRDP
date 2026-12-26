using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using HvRDP.Security;
using HvRDP.Transport;
using static HvRDP.Tests.TransportSecurity.OfflineIo;

namespace HvRDP.Tests.TransportSecurity;

[TestClass]
public sealed class CredSspTests
{
    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "ReadTsRequestAsync")]
    private static extern Task<(CredSspClient.TsRequestMessage Message, int Buffered)> Read(
        CredSspClient? type, VmConnectTransport transport, byte[] scratch,
        int buffered, IHvRdpPacketTap? tap, CancellationToken token);

    private static byte[] Nonce => Enumerable.Range(0, 32).Select(i => (byte)i).ToArray();
    private static byte[] PublicKey => [0xFF, 0xFE, 0x00, 0x30, 0x80, 0x01];

    [TestMethod]
    [DataRow(2)]
    [DataRow(3)]
    [DataRow(4)]
    [DataRow(5)]
    [DataRow(6)]
    public void BindingSeparatesDirectionsAndUsesVersionSpecificNonce(int version)
    {
        byte[] nonce = Nonce;
        byte[] key = PublicKey;
        byte[] outgoing = CredSspClient.BuildClientPubKeyBindingPlaintext(version, nonce, key);
        byte[] expected = version < 5 ? PublicKey :
            SHA256.HashData([.. "CredSSP Client-To-Server Binding Hash\0"u8, .. nonce, .. key]);
        CollectionAssert.AreEqual(expected, outgoing);
        byte[] reply = version < 5 ? [0x00, 0xFE, 0x00, 0x30, 0x80, 0x01] :
            SHA256.HashData([.. "CredSSP Server-To-Client Binding Hash\0"u8, .. nonce, .. key]);
        Assert.IsTrue(CredSspClient.VerifyServerPubKeyBindingPlaintext(version, nonce, key, reply));
        Assert.IsFalse(CredSspClient.VerifyServerPubKeyBindingPlaintext(version, nonce, key, outgoing));
        nonce[^1] ^= 1;
        Assert.AreEqual(version < 5, CredSspClient.VerifyServerPubKeyBindingPlaintext(version, nonce, key, reply));
        CollectionAssert.AreEqual(PublicKey, key);
    }

    [TestMethod]
    [DataRow(2, "")]
    [DataRow(3, "00FE003080")]
    [DataRow(4, "00FE00308002")]
    [DataRow(4, "00FE0030800100")]
    [DataRow(5, "00FE00308001")]
    [DataRow(6, "")]
    public void EmptyShortOrIncorrectBindingDoesNotValidate(int version, string hex)
    {
        Assert.IsFalse(CredSspClient.VerifyServerPubKeyBindingPlaintext(version, Nonce, PublicKey, Convert.FromHexString(hex)));
    }

    [TestMethod]
    [DataRow(2, 1)]
    [DataRow(3, 115)]
    [DataRow(4, 127)]
    [DataRow(5, 128)]
    [DataRow(6, 256)]
    public void RequestOwnsItsDecodedFields(int version, int bytes)
    {
        byte[] token = Enumerable.Range(0, bytes).Select(i => (byte)(i + 3)).ToArray();
        byte[] nonce = version >= 5 ? Nonce : [];
        byte[] encoded = CredSspClient.EncodeTsRequest(version, token, [0, 1], PublicKey, nonce);
        Assert.IsTrue(CredSspClient.TryDecodeTsRequest(encoded, out var msg));
        Array.Clear(encoded);
        Assert.AreEqual(version, msg.Version);
        CollectionAssert.AreEqual(token, msg.NegoToken);
        CollectionAssert.AreEqual(new byte[] { 0, 1 }, msg.AuthInfo);
        CollectionAssert.AreEqual(PublicKey, msg.PubKeyAuth);
        Assert.IsNull(msg.ErrorCode);
        if (version >= 5) CollectionAssert.AreEqual(nonce, msg.ClientNonce);
        else Assert.IsNull(msg.ClientNonce);
    }

    [TestMethod]
    [DataRow("00", 0u)]
    [DataRow("7F", 127u)]
    [DataRow("0080", 128u)]
    [DataRow("80000000", 0x80000000u)]
    [DataRow("C000006D", 0xC000006Du)]
    [DataRow("FF", uint.MaxValue)]
    public async Task FragmentedErrorCodeRetainsUnsignedBitPattern(string number, uint expected)
    {
        byte[] value = Convert.FromHexString(number);
        byte[] frame = [0x30, (byte)(9 + value.Length), 0xA0, 3, 2, 1, 6,
            0xA4, (byte)(2 + value.Length), 2, (byte)value.Length, .. value];
        using var wire = new FragmentStream(frame, 1);
        var transport = new VmConnectTransport(wire, wire);
        try
        {
            var (message, tail) = await Read(null, transport, new byte[64], 0, null, default)
                .WaitAsync(TimeSpan.FromSeconds(5));
            Assert.AreEqual(expected, message.ErrorCode);
            Assert.AreEqual(0, tail);
            Assert.IsNull(message.NegoToken);
            Assert.AreEqual(frame.Length, wire.Reads);
        }
        finally { await Close(transport); }
    }

    [TestMethod]
    [DataRow("3005A003020106", -1)]
    [DataRow("3009A003020106A1023000", -1)]
    [DataRow("300FA003020106A10830063004A0020400", 0)]
    [DataRow("3010A003020106A10930073005A0030401FF", 1)]
    public void DecoderDistinguishesMissingEmptyAndNonemptyToken(string hex, int length)
    {
        Assert.IsTrue(CredSspClient.TryDecodeTsRequest(Convert.FromHexString(hex), out var message));
        Assert.AreEqual(6, message.Version);
        Assert.AreEqual(length, message.NegoToken?.Length ?? -1);
    }

    [TestMethod]
    [DataRow("3000")]
    [DataRow("3005A00302010600")]
    [DataRow("3005A0030201063000")]
    [DataRow("3006A003020106A1")]
    [DataRow("3006A00402010600")]
    [DataRow("3005A003040106")]
    [DataRow("3005A003020206")]
    [DataRow("3005A103020106")]
    [DataRow("3005A403020100")]
    [DataRow("3005A0030201")]
    [DataRow("3009A003020106A1020400")]
    [DataRow("300BA003020106A10430020400")]
    [DataRow("300AA003020106A203040000")]
    [DataRow("300AA003020106A303040000")]
    [DataRow("300AA003020106A403040100")]
    [DataRow("300AA003020106A503040000")]
    public void MalformedRequestDoesNotPublishPartialResults(string hex)
    {
        Assert.IsFalse(CredSspClient.TryDecodeTsRequest(Convert.FromHexString(hex), out var message));
        Assert.AreEqual(default, message);
    }

    [TestMethod]
    [DataRow("A10A30083006A0040401FE00")]
    [DataRow("A10A30083006A0030401FE00")]
    [DataRow("A10A30083005A0030401FE00")]
    public void NestedNegoTokenCannotHideATrailingPartialTag(string field)
    {
        byte[] frame = [0x30, 17, 0xA0, 3, 2, 1, 6, .. Convert.FromHexString(field)];
        Assert.IsFalse(CredSspClient.TryDecodeTsRequest(frame, out _), $"Unconsumed byte in {field}");
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("3005A0030201")]
    [DataRow("3080")]
    [DataRow("3082FFFD")]
    [DataRow("3000")]
    [DataRow("307F010203040506")]
    public async Task RequestReaderMapsEofQuotaDecodeAndFullScratchToAuthenticationFailure(string hex)
    {
        using var wire = new FragmentStream(Convert.FromHexString(hex), 7);
        var transport = new VmConnectTransport(wire, wire);
        try
        {
            await Reject(Read(null, transport, new byte[8], 0, null, default),
                HvRdpErrorCode.CredSspAuthenticationFailed).WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally { await Close(transport); }
    }

    [TestMethod]
    public async Task CoalescedRecordsAreShiftedAndSecondReadAvoidsIo()
    {
        byte[] first = CredSspClient.EncodeTsRequest(2, new byte[128], [], [], []);
        byte[] second = CredSspClient.EncodeTsRequest(6, [], [], PublicKey, Nonce);
        using var wire = new FragmentStream([.. first, .. second], 4096, true);
        var transport = new VmConnectTransport(wire, wire);
        try
        {
            var scratch = new byte[4096];
            var a = await Read(null, transport, scratch, 0, null, default).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.AreEqual(2, a.Message.Version);
            Assert.AreEqual(second.Length, a.Buffered);
            Assert.IsTrue(scratch.AsSpan(0, a.Buffered).SequenceEqual(second));
            var b = await Read(null, transport, scratch, a.Buffered, null, default).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.AreEqual(6, b.Message.Version);
            CollectionAssert.AreEqual(PublicKey, b.Message.PubKeyAuth);
            Assert.AreEqual(0, b.Buffered);
            Assert.AreEqual(1, wire.Reads);
        }
        finally { await Close(transport); }
    }

    [TestMethod]
    public void EmptyCredentialsIncludeThreeDistinctEmptyStrings()
    {
        Assert.AreEqual("3017A003020101A110040E300CA0020400A1020400A2020400",
            Convert.ToHexString(CredSspClient.EncodeEmptyTsPasswordCredentials()));
    }
}

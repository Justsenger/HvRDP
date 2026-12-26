using System.Security.Cryptography;
using HvRDP.Security;
using static HvRDP.Tests.TransportSecurity.OfflineIo;

namespace HvRDP.Tests.TransportSecurity;

[TestClass]
public sealed class AuthenticationFlowTests
{
    // All payloads are synthetic. The fixture has no native authentication provider.
    private sealed class Conversation(int version, string scenario) : MemoryStream
    {
        internal List<CredSspClient.TsRequestMessage> Sent { get; } = [];
        private ReadOnlyMemory<byte> _reply;

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var count = Math.Min(buffer.Length, _reply.Length);
            _reply[..count].CopyTo(buffer);
            _reply = _reply[count..];
            return new(count);
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Assert.IsTrue(_reply.IsEmpty);
            Assert.IsTrue(CredSspClient.TryDecodeTsRequest(buffer.Span, out var message));
            Sent.Add(message);
            Assert.AreEqual(6, message.Version);
            switch (Sent.Count)
            {
                case 1:
                    Assert.IsNotNull(message.ClientNonce);
                    Assert.AreEqual(32, message.ClientNonce.Length);
                    Assert.IsNull(message.AuthInfo);
                    Assert.IsNull(message.PubKeyAuth);
                    CollectionAssert.AreEqual(new byte[] { 0x11 }, message.NegoToken);
                    _reply = scenario switch
                    {
                        "error-first" => Convert.FromHexString("300DA003020106A4060204C000006D"),
                        "absent" => Convert.FromHexString("3005A003020106"),
                        "empty-list" => Convert.FromHexString("3009A003020106A1023000"),
                        "empty-token" => Convert.FromHexString("300FA003020106A10830063004A0020400"),
                        _ => CredSspClient.EncodeTsRequest(version, [0x22], [], [], [])
                    };
                    break;
                case 2:
                    Assert.IsNull(message.AuthInfo);
                    Assert.IsNull(message.NegoToken);
                    var nonce = Sent[0].ClientNonce!;
                    if (version < 5) Assert.IsNull(message.ClientNonce);
                    else CollectionAssert.AreEqual(nonce, message.ClientNonce);
                    byte[] expected = version < 5 ? [0x30, 2, 1] :
                        SHA256.HashData([.. "CredSSP Client-To-Server Binding Hash\0"u8, .. nonce, 0x30, 2, 1]);
                    CollectionAssert.AreEqual(expected, message.PubKeyAuth);
                    byte[] response = version < 5 ? [0x31, 2, 1] :
                        SHA256.HashData([.. "CredSSP Server-To-Client Binding Hash\0"u8, .. nonce, 0x30, 2, 1]);
                    if (scenario == "mismatch") response[^1] ^= 1;
                    byte[] encoded = CredSspClient.EncodeTsRequest(version, [], [], response, []);
                    _reply = scenario switch
                    {
                        "error-second" => Convert.FromHexString("300DA003020106A40602048009030C"),
                        "missing-binding" => Convert.FromHexString("3005A003020106"),
                        "empty-binding" => Convert.FromHexString("3009A003020106A3020400"),
                        "trailing" => (byte[])[.. encoded, 0x30],
                        _ => encoded
                    };
                    break;
                case 3:
                    Assert.IsNull(message.PubKeyAuth);
                    Assert.IsNull(message.ClientNonce);
                    Assert.IsNull(message.NegoToken);
                    CollectionAssert.AreEqual(CredSspClient.EncodeEmptyTsPasswordCredentials(), message.AuthInfo);
                    break;
                default:
                    Assert.Fail("Unexpected extra request.");
                    break;
            }
            return ValueTask.CompletedTask;
        }
    }

    [TestMethod]
    [DataRow(2)]
    [DataRow(3)]
    [DataRow(4)]
    [DataRow(5)]
    [DataRow(6)]
    public async Task ScriptedNegotiationEndsWithEmptyCredentials(int version)
    {
        using var stream = new Conversation(version, "valid");
        await OfflineSource.Authenticate(stream).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(3, stream.Sent.Count);
    }

    [TestMethod]
    [DataRow(6, "error-first", 1, "0xC000006D")]
    [DataRow(6, "absent", 1, "omitted negoTokens")]
    [DataRow(6, "empty-list", 1, "omitted negoTokens")]
    [DataRow(6, "empty-token", 1, "omitted negoTokens")]
    [DataRow(6, "error-second", 2, "0x8009030C")]
    [DataRow(6, "missing-binding", 2, "did not include pubKeyAuth")]
    [DataRow(6, "empty-binding", 2, "did not include pubKeyAuth")]
    [DataRow(2, "mismatch", 2, "verification failed")]
    [DataRow(4, "mismatch", 2, "verification failed")]
    [DataRow(5, "mismatch", 2, "verification failed")]
    [DataRow(6, "mismatch", 2, "verification failed")]
    public async Task AuthenticationFailureStopsBeforeFinalRequest(int version, string scenario, int sent, string detail)
    {
        using var stream = new Conversation(version, scenario);
        var failure = await Reject(OfflineSource.Authenticate(stream), HvRdpErrorCode.CredSspAuthenticationFailed)
            .WaitAsync(TimeSpan.FromSeconds(5));
        StringAssert.Contains(failure.Message, detail);
        Assert.AreEqual(sent, stream.Sent.Count);
        Assert.IsTrue(stream.Sent.All(request => request.AuthInfo is null));
    }

    [TestMethod]
    [DataRow(4)]
    [DataRow(6)]
    public async Task TrailingByteAfterValidReplyPreventsHandshakeSuccess(int version)
    {
        using var stream = new Conversation(version, "trailing");
        var ex = await Reject(OfflineSource.Authenticate(stream)).WaitAsync(TimeSpan.FromSeconds(5));
        StringAssert.Contains(ex.Message, "trailing bytes");
    }
}

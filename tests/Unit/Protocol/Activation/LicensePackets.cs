using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using HvRDP.Protocol;
using HvRDP.Security;
using static HvRDP.Protocol.RdpClientLicensing;
using static HvRDP.Tests.ProtocolActivation.Packets;

namespace HvRDP.Tests.ProtocolActivation;

internal static class LicensePackets
{
    private static readonly Lazy<byte[]> s_certificate = new(CreateCertificate);

    private static byte[] CreateCertificate()
    {
        using RSA key = RSA.Create(2048);
        var request = new CertificateRequest("CN=OfflineTest", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var now = DateTimeOffset.UtcNow;
        using var certificate = request.CreateSelfSigned(now.AddDays(-1), now.AddDays(1));
        byte[] der = certificate.RawData;
        return [.. Le32(2), .. Le32(1), .. Field(der)];
    }

    internal static byte[] Certificate => s_certificate.Value;
    internal static RdpClientLicensing Client(bool fallback = true)
        => new(fallback ? Certificate : [], "TEST-HOST", "sample");

    internal static byte[] Field(byte[] bytes) => [.. Le32((uint)bytes.Length), .. bytes];
    internal static byte[] Blob(ushort type, byte[] bytes) => [.. Le16(type), .. Le16(bytes.Length), .. bytes];
    internal static byte[] License(byte type, byte[] body, byte version = PreambleVersion30)
        => [type, version, .. Le16(4 + body.Length), .. body];

    internal static byte[] Alert(uint code, uint transition)
        => License(MsgErrorAlert, [.. Le32(code), .. Le32(transition), .. Blob(BbErrorBlob, [])]);

    internal static byte[] Request(bool inline = false, int scopes = 1, bool any = false)
    {
        byte[] scope = Blob(any ? BbAnyBlob : BbScopeBlob, "lab\0"u8.ToArray());
        return License(MsgLicenseRequest, [
            .. Enumerable.Range(1, 32).Select(i => (byte)i), .. Le32(0x40000),
            .. Field([65, 0, 0, 0]), .. Field([66, 0, 0, 0]),
            .. Blob(any ? BbAnyBlob : BbKeyExchgAlgBlob, Le32(KeyExchangeAlgRsa)),
            .. Blob(any ? BbAnyBlob : BbCertificateBlob, inline ? Certificate : []),
            .. Le32((uint)scopes), .. Enumerable.Repeat(scope, scopes).SelectMany(item => item)]);
    }

    internal static byte[] GrantBody()
        => [.. Le32(1), .. Field("lab\0"u8.ToArray()), .. Field([65, 0, 0, 0]),
            .. Field([66, 0, 0, 0]), .. Field([1, 2, 3, 4])];

    internal static byte[] Authenticated(RdpClientLicensing client, byte type, byte[] clear)
    {
        byte[] mac = new byte[16];
        ComputeLicenseMac(client.MacSaltKey, clear, mac);
        var cipher = TransformRc4WithLicenseKey(client.LicensingEncryptionKey, clear);
        byte[] prefix = type == MsgPlatformChallenge ? Le32(0) : [];
        return License(type, [.. prefix, .. Blob(BbEncryptedDataBlob, cipher), .. mac]);
    }

    internal static byte[] Challenge(RdpClientLicensing client)
        => Authenticated(client, MsgPlatformChallenge, "CHECK\0"u8.ToArray());

    internal static byte[] ExpectResponse(RdpClientLicensing client, byte[] packet, byte expected)
    {
        Assert.IsTrue(client.TryProcessServerPacket(packet, out var response, out bool done));
        Assert.IsFalse(done);
        Assert.IsFalse(client.IsCompleted);
        Assert.IsNotNull(response);
        Assert.AreEqual(expected, response[0]);
        Assert.AreEqual((byte)(PreambleVersion30 | ExtendedErrorMsgSupported), response[1]);
        Assert.AreEqual(response.Length, (int)Word(response, 2));
        return response;
    }

    internal static void ExpectRejected(RdpClientLicensing client, byte[] packet)
    {
        bool before = client.IsCompleted;
        Assert.IsFalse(client.TryProcessServerPacket(packet, out var response, out bool done));
        Assert.IsNull(response);
        Assert.IsFalse(done);
        Assert.AreEqual(before, client.IsCompleted);
    }

    internal static void ExpectDone(RdpClientLicensing client, byte[] packet)
    {
        Assert.IsTrue(client.TryProcessServerPacket(packet, out var response, out bool done));
        Assert.IsNull(response);
        Assert.IsTrue(done);
        Assert.IsTrue(client.IsCompleted);
    }

    internal static byte[] Envelope(byte[] packet, StandardRdpSecurity? server)
        => server is null ? Header(SecurityHeader.SecLicensePkt, packet, (ushort)packet.Length)
            : server.WrapSlowPathPayload(SecurityHeader.SecLicensePkt, packet);
}

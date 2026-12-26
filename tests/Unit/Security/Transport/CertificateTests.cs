using System.Buffers.Binary;
using System.Numerics;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using HvRDP.Protocol;
using HvRDP.Security;

namespace HvRDP.Tests.TransportSecurity;

[TestClass]
public sealed class CertificateTests
{
    internal static X509Certificate2 LocalCertificate()
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
    }

    // The parser only consumes the public-key portion. All declared sizes include the eight padding bytes.
    private static byte[] RsaBlob(int bytes = 64, uint exponent = 65537)
    {
        byte[] data = new byte[36 + bytes + 8];
        data[0] = data[4] = data[8] = 1;
        data[12] = 6;
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(14), (ushort)(bytes + 28));
        "RSA1"u8.CopyTo(data.AsSpan(16));
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(20), bytes + 8);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(24), bytes * 8);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(28), bytes - 1);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(32), exponent);
        data[36] = 0x73;
        data[35 + bytes] = 0x91;
        return data;
    }

    private static bool Extract(byte[] data) =>
        ServerCertificate.TryExtractServerRsaPublicKey(data, out _, out _, out _);

    [TestMethod]
    [DataRow(64, false)]
    [DataRow(128, true)]
    [DataRow(256, false)]
    [DataRow(2048, true)]
    public void Rsa1ReadsUnsignedLittleEndianIncludingHighBit(int size, bool temporary)
    {
        byte[] data = RsaBlob(size);
        if (temporary) data[3] = 0x80;
        Assert.IsTrue(ServerCertificate.TryExtractServerRsaPublicKey(data, out var n, out var e, out var width));
        Assert.AreEqual(size, width);
        Assert.AreEqual(new BigInteger(65537), e);
        Assert.AreEqual((new BigInteger(0x91) << (8 * (size - 1))) + 0x73, n);
    }

    [TestMethod]
    [DataRow(0u)]
    [DataRow(1u)]
    [DataRow(2u)]
    [DataRow(65536u)]
    [DataRow(4294967294u)]
    public void RejectInvalidPublicExponent(uint exponent)
    {
        Assert.IsFalse(Extract(RsaBlob(exponent: exponent)), $"Accepted exponent {exponent}");
    }

    [TestMethod]
    [DataRow(0, 0)]
    [DataRow(1, 0)]
    [DataRow(2, 128)]
    [DataRow(3, 0)]
    [DataRow(3, 1)]
    [DataRow(115, 63)]
    public void RejectZeroUnitEvenOrShortModulus(int low, int high)
    {
        var data = RsaBlob();
        data[36] = (byte)low;
        data[99] = (byte)high;
        Assert.IsFalse(Extract(data), "Declared 512-bit modulus is inconsistent or invalid.");
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(1)]
    [DataRow(63)]
    [DataRow(2049)]
    public void RejectWidthsOutsideExtractorRange(int size) => Assert.IsFalse(Extract(RsaBlob(size)));

    [TestMethod]
    [DataRow(0, 0u)]
    [DataRow(0, 3u)]
    [DataRow(4, 2u)]
    [DataRow(8, 0u)]
    [DataRow(12, 0x005C0005u)]
    [DataRow(12, 0x005B0006u)]
    [DataRow(12, 0x005D0006u)]
    [DataRow(16, 0x32415352u)]
    [DataRow(20, 8u)]
    [DataRow(20, 71u)]
    [DataRow(20, 73u)]
    [DataRow(20, uint.MaxValue)]
    [DataRow(24, 511u)]
    [DataRow(24, 513u)]
    [DataRow(24, 519u)]
    [DataRow(24, 520u)]
    [DataRow(24, 16385u)]
    [DataRow(28, 62u)]
    [DataRow(28, 64u)]
    public void InconsistentRsa1HeaderIsRejected(int offset, uint replacement)
    {
        byte[] data = RsaBlob();
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(offset), replacement);
        Assert.IsFalse(Extract(data), $"Accepted field at offset {offset} with value {replacement}");
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(11)]
    [DataRow(15)]
    [DataRow(35)]
    [DataRow(99)]
    [DataRow(107)]
    public void IncompleteRsa1BlobIsRejected(int end)
    {
        byte[] data = RsaBlob()[..end];
        Assert.IsFalse(Extract(data));
        var ex = Assert.ThrowsExactly<HvRdpProtocolException>(() => StandardRdpSecurity.CreateClientHandshake(
            StandardRdpSecurity.EncryptionMethod128Bit, StandardRdpSecurity.EncryptionLevelHigh,
            new byte[32], data, out _));
        Assert.AreEqual(HvRdpErrorCode.SecurityLayerFailed, ex.ErrorCode);
    }

    [TestMethod]
    [DataRow(0u, 1u)]
    [DataRow(33u, 1u)]
    [DataRow(uint.MaxValue, 1u)]
    [DataRow(1u, 0u)]
    [DataRow(1u, 1u)]
    [DataRow(1u, 2u)]
    [DataRow(1u, uint.MaxValue)]
    [DataRow(2u, 1u)]
    public void InvalidChainTableOrInvalidLeafIsRejected(uint count, uint length)
    {
        byte[] data = new byte[13];
        data[0] = 2;
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(4), count);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(8), length);
        Assert.IsFalse(Extract(data));
    }

    private static byte[] Chain(params X509Certificate2[] certificates)
    {
        using var output = new MemoryStream();
        using var writer = new BinaryWriter(output);
        writer.Write(2u);
        writer.Write(certificates.Length);
        foreach (var cert in certificates)
        {
            writer.Write(cert.RawDataMemory.Length);
            writer.Write(cert.RawDataMemory.Span);
        }
        return output.ToArray();
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void LastCertificateDeterminesWhetherRsaIsAvailable(bool rsaLast)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=local-test", key, HashAlgorithmName.SHA256);
        using var ec = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow.AddHours(1));
        using var rsa = LocalCertificate();
        byte[] data = rsaLast ? Chain(ec, rsa) : Chain(rsa, ec);
        Assert.AreEqual(rsaLast, ServerCertificate.TryExtractServerRsaPublicKey(data, out var n, out var e, out var width));
        if (!rsaLast) return;
        using var publicKey = rsa.GetRSAPublicKey();
        Assert.IsNotNull(publicKey);
        var parameters = publicKey.ExportParameters(false);
        Assert.AreEqual(new BigInteger(parameters.Modulus, true, true), n);
        Assert.AreEqual(new BigInteger(parameters.Exponent, true, true), e);
        Assert.AreEqual(256, width);
    }

    [TestMethod]
    public void EquivalentV1AndV2KeysProduceIdenticalExchangeWithFixedInputs()
    {
        using var certificate = LocalCertificate();
        using var rsa = certificate.GetRSAPublicKey();
        Assert.IsNotNull(rsa);
        RSAParameters key = rsa.ExportParameters(false);
        Assert.IsNotNull(key.Modulus);
        var v1 = RsaBlob(key.Modulus.Length);
        key.Modulus.AsSpan().CopyTo(v1.AsSpan(36));
        v1.AsSpan(36, key.Modulus.Length).Reverse();
        byte[] client = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();

        byte[] Exchange(byte[] data)
        {
            var layer = StandardRdpSecurity.CreateClientHandshake(StandardRdpSecurity.EncryptionMethod128Bit,
                StandardRdpSecurity.EncryptionLevelHigh, new byte[32], data, out byte[] packet, client);
            Assert.IsTrue(layer.IsEncrypted);
            Assert.AreEqual(272, packet.Length);
            Assert.AreEqual(264u, BinaryPrimitives.ReadUInt32LittleEndian(packet.AsSpan(4)));
            Assert.IsFalse(packet.AsSpan(^8).ContainsAnyExcept((byte)0));
            return packet;
        }
        CollectionAssert.AreEqual(Exchange(v1), Exchange(Chain(certificate)));
    }
}

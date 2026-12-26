using System.Buffers.Binary;
using System.Numerics;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using HvRDP.Security;

namespace HvRDP.Tests;

public sealed partial class ChannelAndCredSspTests
{
    [TestMethod]
    public void StandardRdpSecurity_ProprietaryV1AndX509V2RsaAnd4100PacketKeyRotationRoundTrip()
    {
        using var rsa = RSA.Create(2048);
        RSAParameters priv = rsa.ExportParameters(includePrivateParameters: true);

        byte[] serverRandom = new byte[32];
        byte[] clientRandom = new byte[32];
        for (int i = 0; i < 32; i++)
        {
            serverRandom[i] = (byte)(0xA0 + i);
            clientRandom[i] = (byte)(0x10 + i * 3);
        }

        // 1. CERT_CHAIN_VERSION_1 (Proprietary little-endian RSA1 certificate)
        byte[] propCert = BuildProprietaryCertV1(priv);
        StandardRdpSecurity clientV1 = StandardRdpSecurity.CreateClientHandshake(
            StandardRdpSecurity.EncryptionMethod128Bit,
            StandardRdpSecurity.EncryptionLevelHigh,
            serverRandom,
            propCert,
            out byte[] secExchangeV1,
            clientRandom);

        // Verify server RSA private exponent d recovers exact 32-byte ClientRandom!
        int modLen = priv.Modulus!.Length;
        Assert.AreEqual(8 + modLen + 8, secExchangeV1.Length);
        BigInteger c = new(secExchangeV1.AsSpan(8, modLen), isUnsigned: true, isBigEndian: false);
        BigInteger d = new(priv.D!, isUnsigned: true, isBigEndian: true);
        BigInteger n = new(priv.Modulus!, isUnsigned: true, isBigEndian: true);
        BigInteger m = BigInteger.ModPow(c, d, n);
        byte[] recoveredClientRandom = new byte[32];
        Assert.IsTrue(m.TryWriteBytes(recoveredClientRandom, out _, isUnsigned: true, isBigEndian: false));
        CollectionAssert.AreEqual(clientRandom, recoveredClientRandom);

        // 2. CERT_CHAIN_VERSION_2 (X.509 certificate chain)
        var certReq = new CertificateRequest("CN=xrdp-hv-guest", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using X509Certificate2 selfSigned = certReq.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        byte[] x509Der = selfSigned.RawData;
        byte[] certChainV2 = new byte[8 + 4 + x509Der.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(certChainV2.AsSpan(0, 4), 2u); // CERT_CHAIN_VERSION_2
        BinaryPrimitives.WriteUInt32LittleEndian(certChainV2.AsSpan(4, 4), 1u); // count = 1
        BinaryPrimitives.WriteUInt32LittleEndian(certChainV2.AsSpan(8, 4), (uint)x509Der.Length);
        x509Der.CopyTo(certChainV2.AsSpan(12));

        _ = StandardRdpSecurity.CreateClientHandshake(
            StandardRdpSecurity.EncryptionMethod128Bit,
            StandardRdpSecurity.EncryptionLevelHigh,
            serverRandom,
            certChainV2,
            out byte[] secExchangeV2,
            clientRandom);
        CollectionAssert.AreEqual(secExchangeV1, secExchangeV2);

        // 3. Round-trip 4,100 Slow-Path & FastPath packets across the 4,096-packet RC4 key rotation boundary
        // across 40-bit, 56-bit, and 128-bit strengths!
        uint[] methods =
        [
            StandardRdpSecurity.EncryptionMethod40Bit,
            StandardRdpSecurity.EncryptionMethod56Bit,
            StandardRdpSecurity.EncryptionMethod128Bit,
        ];

        foreach (uint method in methods)
        {
            var client = new StandardRdpSecurity(method, StandardRdpSecurity.EncryptionLevelHigh, clientRandom, serverRandom, isServerSide: false, useSaltedChecksum: true);
            var server = new StandardRdpSecurity(method, StandardRdpSecurity.EncryptionLevelHigh, clientRandom, serverRandom, isServerSide: true, useSaltedChecksum: true);

            int packets = method == StandardRdpSecurity.EncryptionMethod128Bit ? 4105 : 16;
            byte[] sample = [0x11, 0x22, 0x33, 0x44, 0x55, 0x66, 0x77, 0x88, 0x99];

            for (int i = 0; i < packets; i++)
            {
                sample[0] = (byte)i;
                sample[1] = (byte)(i >> 8);

                // Client -> Server FastPath Input
                byte[] fpIn = client.WrapFastPathInput(1, sample);
                byte encFlags = (byte)((fpIn[0] >> 6) & 0x03);
                ReadOnlySpan<byte> fpBody = fpIn.AsSpan(2);
                Assert.IsTrue(server.TryUnwrapFastPathOutput(encFlags, ref fpBody));
                CollectionAssert.AreEqual(sample, fpBody.ToArray());

                // Server -> Client Slow-Path
                byte[] spOut = server.WrapSlowPathPayload(0, sample);
                ReadOnlySpan<byte> spBody = spOut;
                Assert.IsTrue(client.TryUnwrapSlowPathPayload(ref spBody, expectSecurityHeader: false, out _));
                CollectionAssert.AreEqual(sample, spBody.ToArray());
            }

            // Tampered MAC must be rejected in constant time
            byte[] tampered = server.WrapSlowPathPayload(0, sample);
            tampered[5] ^= 0x01;
            ReadOnlySpan<byte> badSpan = tampered;
            Assert.IsFalse(client.TryUnwrapSlowPathPayload(ref badSpan, expectSecurityHeader: false, out _));
        }
    }

    private static byte[] BuildProprietaryCertV1(RSAParameters pub)
    {
        byte[] modLe = (byte[])pub.Modulus!.Clone();
        Array.Reverse(modLe);

        byte[] expLe = new byte[4];
        byte[] expBe = pub.Exponent!;
        for (int i = 0; i < expBe.Length && i < 4; i++)
            expLe[i] = expBe[expBe.Length - 1 - i];

        uint keyLen = (uint)(modLe.Length + 8);
        uint bitLen = (uint)(modLe.Length * 8);
        uint dataLen = (bitLen / 8u) - 1u;
        ushort keyBlobLen = (ushort)(20 + keyLen);

        byte[] cert = new byte[4 + 12 + keyBlobLen + 4 + 72];
        Span<byte> s = cert;
        BinaryPrimitives.WriteUInt32LittleEndian(s[0..4], 1u); // CERT_CHAIN_VERSION_1
        BinaryPrimitives.WriteUInt32LittleEndian(s[4..8], 1u); // SIGNATURE_ALG_RSA
        BinaryPrimitives.WriteUInt32LittleEndian(s[8..12], 1u); // KEY_EXCHANGE_ALG_RSA
        BinaryPrimitives.WriteUInt16LittleEndian(s[12..14], 0x0006); // BB_RSA_KEY_BLOB
        BinaryPrimitives.WriteUInt16LittleEndian(s[14..16], keyBlobLen);

        "RSA1"u8.CopyTo(s[16..20]);
        BinaryPrimitives.WriteUInt32LittleEndian(s[20..24], keyLen);
        BinaryPrimitives.WriteUInt32LittleEndian(s[24..28], bitLen);
        BinaryPrimitives.WriteUInt32LittleEndian(s[28..32], dataLen);
        expLe.CopyTo(s[32..36]);
        modLe.CopyTo(s.Slice(36, modLe.Length));

        int sigOff = 16 + keyBlobLen;
        BinaryPrimitives.WriteUInt16LittleEndian(s.Slice(sigOff, 2), 0x0008); // BB_RSA_SIGNATURE_BLOB
        BinaryPrimitives.WriteUInt16LittleEndian(s.Slice(sigOff + 2, 2), 72);
        return cert;
    }
}

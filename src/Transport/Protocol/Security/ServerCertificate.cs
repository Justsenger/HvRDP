using System.Buffers.Binary;
using System.Numerics;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace HvRDP.Protocol;

internal static class ServerCertificate
{
    private const uint CertChainVersionMask = 0x7FFFFFFFu;
    private const uint CertChainVersion1 = 0x00000001u;
    private const uint CertChainVersion2 = 0x00000002u;
    private const uint SignatureAlgRsa = 0x00000001u;
    private const uint KeyExchangeAlgRsa = 0x00000001u;
    private const ushort BbRsaKeyBlob = 0x0006;

    public static bool TryExtractServerRsaPublicKey(
        ReadOnlySpan<byte> certBlob,
        out BigInteger modulus,
        out BigInteger exponent,
        out int modulusByteLength)
    {
        modulus = default;
        exponent = default;
        modulusByteLength = 0;

        if (certBlob.Length < 12)
            return false;

        uint dwVersion = BinaryPrimitives.ReadUInt32LittleEndian(certBlob[0..4]);
        ReadOnlySpan<byte> body = certBlob[4..];

        switch (dwVersion & CertChainVersionMask)
        {
            case CertChainVersion1:
            {
                // PROPRIETARYSERVERCERTIFICATE
                if (body.Length < 12)
                    return false;

                uint sigAlg = BinaryPrimitives.ReadUInt32LittleEndian(body[0..4]);
                uint keyAlg = BinaryPrimitives.ReadUInt32LittleEndian(body[4..8]);
                ushort keyBlobType = BinaryPrimitives.ReadUInt16LittleEndian(body[8..10]);
                ushort keyBlobLen = BinaryPrimitives.ReadUInt16LittleEndian(body[10..12]);
                if (sigAlg != SignatureAlgRsa || keyAlg != KeyExchangeAlgRsa || keyBlobType != BbRsaKeyBlob)
                    return false;

                body = body[12..];
                if (keyBlobLen < 28 || body.Length < keyBlobLen)
                    return false;

                ReadOnlySpan<byte> rsaBlob = body[..keyBlobLen];
                if (!rsaBlob[..4].SequenceEqual("RSA1"u8))
                    return false;

                uint keyLen = BinaryPrimitives.ReadUInt32LittleEndian(rsaBlob[4..8]);
                uint bitLen = BinaryPrimitives.ReadUInt32LittleEndian(rsaBlob[8..12]);
                uint dataLen = BinaryPrimitives.ReadUInt32LittleEndian(rsaBlob[12..16]);
                ReadOnlySpan<byte> pubExpLe = rsaBlob[16..20];

                if (keyLen <= 8 || keyLen > 2056 || 20UL + keyLen > (ulong)rsaBlob.Length)
                    return false;
                if (bitLen < 512 || bitLen > 16384 || (bitLen & 7u) != 0 || keyLen != (bitLen / 8u) + 8u || dataLen != (bitLen / 8u) - 1u)
                    return false;

                int modLen = (int)(keyLen - 8u);
                ReadOnlySpan<byte> modLe = rsaBlob.Slice(20, modLen);
                // Two (k/2)-bit primes yield a modulus >= 2^(k-2) (e.g. xrdp 0.9.24's 512-bit RSA1 cert has top byte 0x70).
                if ((modLe[^1] & 0xC0) == 0)
                    return false;

                modulus = new BigInteger(modLe, isUnsigned: true, isBigEndian: false);
                exponent = new BigInteger(pubExpLe, isUnsigned: true, isBigEndian: false);
                modulusByteLength = modLen;
                return modulus.Sign > 0 && !modulus.IsEven && exponent >= 3 && !exponent.IsEven;
            }

            case CertChainVersion2:
            {
                // X509_CERTIFICATE_CHAIN
                if (body.Length < 4)
                    return false;

                uint count = BinaryPrimitives.ReadUInt32LittleEndian(body[0..4]);
                if (count == 0 || count > 32)
                    return false;

                body = body[4..];
                ReadOnlySpan<byte> leafDer = default;
                for (uint i = 0; i < count; i++)
                {
                    if (body.Length < 4)
                        return false;
                    uint cbCert = BinaryPrimitives.ReadUInt32LittleEndian(body[0..4]);
                    body = body[4..];
                    if (cbCert == 0 || cbCert > (uint)body.Length)
                        return false;
                    leafDer = body[..(int)cbCert];
                    body = body[(int)cbCert..];
                }

                try
                {
                    using X509Certificate2 x509 = X509CertificateLoader.LoadCertificate(leafDer);
                    using RSA? rsa = x509.GetRSAPublicKey();
                    if (rsa is null)
                        return false;

                    RSAParameters p = rsa.ExportParameters(includePrivateParameters: false);
                    if (p.Modulus is not { Length: >= 64 and <= 2048 } || p.Exponent is not { Length: >= 1 and <= 16 })
                        return false;

                    modulus = new BigInteger(p.Modulus, isUnsigned: true, isBigEndian: true);
                    exponent = new BigInteger(p.Exponent, isUnsigned: true, isBigEndian: true);
                    modulusByteLength = p.Modulus.Length;
                    return modulus.Sign > 0 && exponent.Sign > 0 && !modulus.IsEven;
                }
                catch
                {
                    return false;
                }
            }

            default:
                return false;
        }
    }
}

using System.Buffers.Binary;
using System.Numerics;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace HvRDP.Security;

internal sealed partial class StandardRdpSecurity
{
    /// <summary>
    /// Parses the server RSA public key from <c>SC_SECURITY</c>, encrypts a fresh 32-byte <c>ClientRandom</c>,
    /// builds the <c>Security Exchange PDU</c> MCS payload, and derives the RC4/MAC session keys.
    /// </summary>
    public static StandardRdpSecurity CreateClientHandshake(
        uint encryptionMethod,
        uint encryptionLevel,
        ReadOnlySpan<byte> serverRandom,
        ReadOnlySpan<byte> serverCertificateBlob,
        out byte[] securityExchangeMcsPayload,
        ReadOnlySpan<byte> clientRandomOverride = default)
    {
        if (serverRandom.Length != 32)
        {
            throw new HvRdpProtocolException(
                HvRdpErrorCode.SecurityLayerFailed,
                $"Guest SC_SECURITY provided invalid ServerRandom length ({serverRandom.Length}, expected 32).");
        }

        if (!TryExtractServerRsaPublicKey(serverCertificateBlob, out BigInteger modulus, out BigInteger exponent, out int modulusBytes))
        {
            throw new HvRdpProtocolException(
                HvRdpErrorCode.SecurityLayerFailed,
                "Failed to extract valid RSA public key from guest SC_SECURITY ServerCertificate.");
        }

        Span<byte> clientRandom = stackalloc byte[32];
        if (!clientRandomOverride.IsEmpty)
        {
            if (clientRandomOverride.Length != 32)
                throw new ArgumentException("clientRandomOverride must be 32 bytes.", nameof(clientRandomOverride));
            clientRandomOverride.CopyTo(clientRandom);
        }
        else
        {
            RandomNumberGenerator.Fill(clientRandom);
        }

        // Unsigned little-endian textbook RSA (y = x^e mod n) + 8-byte zero padding.
        BigInteger x = new(clientRandom, isUnsigned: true, isBigEndian: false);
        if (x >= modulus || modulus.Sign <= 0 || exponent.Sign <= 0)
        {
            throw new HvRdpProtocolException(
                HvRdpErrorCode.SecurityLayerFailed,
                "Invalid RSA modulus/exponent parameters in guest SC_SECURITY certificate.");
        }

        BigInteger y = BigInteger.ModPow(x, exponent, modulus);
        uint encryptedFieldLen = checked((uint)(modulusBytes + 8));
        securityExchangeMcsPayload = new byte[4 + 4 + encryptedFieldLen];

        Span<byte> pdu = securityExchangeMcsPayload;
        BinaryPrimitives.WriteUInt16LittleEndian(pdu[0..2], (ushort)(SecExchangePkt | SecLicenseEncryptSc));
        BinaryPrimitives.WriteUInt16LittleEndian(pdu[2..4], 0);
        BinaryPrimitives.WriteUInt32LittleEndian(pdu[4..8], encryptedFieldLen);

        if (!y.TryWriteBytes(pdu.Slice(8, modulusBytes), out _, isUnsigned: true, isBigEndian: false))
        {
            throw new HvRdpProtocolException(
                HvRdpErrorCode.SecurityLayerFailed,
                "RSA modular exponentiation result exceeded server modulus byte length.");
        }

        return new StandardRdpSecurity(encryptionMethod, encryptionLevel, clientRandom, serverRandom, isServerSide: false);
    }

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
                if (bitLen < 512 || bitLen > 16384 || keyLen != (bitLen / 8u) + 8u || dataLen != (bitLen / 8u) - 1u)
                    return false;

                int modLen = (int)(keyLen - 8u);
                ReadOnlySpan<byte> modLe = rsaBlob.Slice(20, modLen);

                modulus = new BigInteger(modLe, isUnsigned: true, isBigEndian: false);
                exponent = new BigInteger(pubExpLe, isUnsigned: true, isBigEndian: false);
                modulusByteLength = modLen;
                return modulus.Sign > 0 && exponent.Sign > 0 && !modulus.IsEven;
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

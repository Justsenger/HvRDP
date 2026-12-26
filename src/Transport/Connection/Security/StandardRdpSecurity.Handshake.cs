using System.Buffers.Binary;
using System.Numerics;
using System.Security.Cryptography;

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
        => Protocol.ServerCertificate.TryExtractServerRsaPublicKey(certBlob, out modulus, out exponent, out modulusByteLength);
}

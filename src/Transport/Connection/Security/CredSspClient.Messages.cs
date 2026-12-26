using System.Security.Cryptography;
using HvRDP.Transport;

namespace HvRDP.Security;

internal sealed unsafe partial class CredSspClient
{
    internal readonly record struct TsRequestMessage(
        int Version,
        byte[]? NegoToken,
        byte[]? AuthInfo,
        byte[]? PubKeyAuth,
        uint? ErrorCode,
        byte[]? ClientNonce);

    internal static byte[] BuildClientPubKeyBindingPlaintext(int peerVersion, ReadOnlySpan<byte> clientNonce, ReadOnlySpan<byte> serverPublicKey)
    {
        if (peerVersion >= 5)
        {
            byte[] input = new byte[ClientToServerBindingPrefix.Length + clientNonce.Length + serverPublicKey.Length];
            ClientToServerBindingPrefix.CopyTo(input);
            clientNonce.CopyTo(input.AsSpan(ClientToServerBindingPrefix.Length));
            serverPublicKey.CopyTo(input.AsSpan(ClientToServerBindingPrefix.Length + clientNonce.Length));
            return SHA256.HashData(input);
        }

        return serverPublicKey.ToArray();
    }

    internal static bool VerifyServerPubKeyBindingPlaintext(
        int peerVersion,
        ReadOnlySpan<byte> clientNonce,
        ReadOnlySpan<byte> serverPublicKey,
        ReadOnlySpan<byte> actualDecrypted)
    {
        if (peerVersion >= 5)
        {
            byte[] input = new byte[ServerToClientBindingPrefix.Length + clientNonce.Length + serverPublicKey.Length];
            ServerToClientBindingPrefix.CopyTo(input);
            clientNonce.CopyTo(input.AsSpan(ServerToClientBindingPrefix.Length));
            serverPublicKey.CopyTo(input.AsSpan(ServerToClientBindingPrefix.Length + clientNonce.Length));
            Span<byte> expectedHash = stackalloc byte[32];
            SHA256.HashData(input, expectedHash);
            return CryptographicOperations.FixedTimeEquals(expectedHash, actualDecrypted);
        }

        if (serverPublicKey.IsEmpty || actualDecrypted.Length != serverPublicKey.Length)
            return false;

        byte[] expectedLegacy = serverPublicKey.ToArray();
        unchecked
        {
            expectedLegacy[0]++;
        }
        return CryptographicOperations.FixedTimeEquals(expectedLegacy, actualDecrypted);
    }

    /// <summary>
    /// Encodes <c>TSCredentials</c> (<c>credType = 1 [TSPasswordCreds]</c>) with empty UTF-16 domain/user/password.
    /// </summary>
    internal static byte[] EncodeEmptyTsPasswordCredentials()
    {
        byte[] emptyOctets = Asn1DerWriter.EncodeOctetString([]);
        byte[] passwordCreds = Asn1DerWriter.EncodeSequence(
            Asn1DerWriter.EncodeContextExplicit(0, emptyOctets), // domainName [0] OCTET STRING
            Asn1DerWriter.EncodeContextExplicit(1, emptyOctets), // userName [1] OCTET STRING
            Asn1DerWriter.EncodeContextExplicit(2, emptyOctets)); // password [2] OCTET STRING

        return Asn1DerWriter.EncodeSequence(
            Asn1DerWriter.EncodeContextExplicit(0, Asn1DerWriter.EncodeInteger(1)), // credType [0] INTEGER (1 = TSPasswordCreds)
            Asn1DerWriter.EncodeContextExplicit(1, Asn1DerWriter.EncodeOctetString(passwordCreds))); // credentials [1] OCTET STRING
    }

    internal static byte[] EncodeTsRequest(
        int version,
        ReadOnlySpan<byte> negoToken,
        ReadOnlySpan<byte> authInfo,
        ReadOnlySpan<byte> pubKeyAuth,
        ReadOnlySpan<byte> clientNonce)
    {
        var fields = new List<byte[]>(5)
        {
            Asn1DerWriter.EncodeContextExplicit(0, Asn1DerWriter.EncodeInteger(version)),
        };

        if (!negoToken.IsEmpty)
        {
            // NegoData ::= SEQUENCE OF SEQUENCE { negoToken [0] OCTET STRING }
            byte[] item = Asn1DerWriter.EncodeSequence(
                Asn1DerWriter.EncodeContextExplicit(0, Asn1DerWriter.EncodeOctetString(negoToken)));
            byte[] negoDataSeq = Asn1DerWriter.EncodeSequence(item);
            fields.Add(Asn1DerWriter.EncodeContextExplicit(1, negoDataSeq));
        }

        if (!authInfo.IsEmpty)
            fields.Add(Asn1DerWriter.EncodeContextExplicit(2, Asn1DerWriter.EncodeOctetString(authInfo)));

        if (!pubKeyAuth.IsEmpty)
            fields.Add(Asn1DerWriter.EncodeContextExplicit(3, Asn1DerWriter.EncodeOctetString(pubKeyAuth)));

        if (!clientNonce.IsEmpty)
            fields.Add(Asn1DerWriter.EncodeContextExplicit(5, Asn1DerWriter.EncodeOctetString(clientNonce)));

        return Asn1DerWriter.EncodeSequence(fields.ToArray());
    }

    internal static bool TryDecodeTsRequest(ReadOnlySpan<byte> der, out TsRequestMessage message)
    {
        message = default;
        var root = new Asn1DerReader(der);
        if (!root.TryReadSequence(out var seq) || root.HasData)
            return false;

        int? version = null;
        byte[]? negoToken = null;
        byte[]? authInfo = null;
        byte[]? pubKeyAuth = null;
        uint? errorCode = null;
        byte[]? clientNonce = null;

        while (seq.HasData)
        {
            if (!seq.TryReadTagAndValue(out byte tag, out var fieldBody))
                return false;

            if ((tag & 0xE0) != 0xA0)
                return false;

            int fieldNum = tag & 0x1F;
            var inner = new Asn1DerReader(fieldBody);
            switch (fieldNum)
            {
                case 0: // version [0] INTEGER
                    if (!inner.TryReadInt32(out int v) || inner.HasData)
                        return false;
                    version = v;
                    break;

                case 1: // negoTokens [1] NegoData
                    if (!inner.TryReadSequence(out var negoSeq) || inner.HasData)
                        return false;
                    while (negoSeq.HasData)
                    {
                        if (!negoSeq.TryReadSequence(out var itemSeq) ||
                            !itemSeq.TryReadContextExplicit(0, out var tokCtx) ||
                            !tokCtx.TryReadOctetString(out var tokBytes) ||
                            tokCtx.HasData || itemSeq.HasData)
                        {
                            return false;
                        }
                        negoToken ??= tokBytes.ToArray();
                    }
                    break;

                case 2: // authInfo [2] OCTET STRING
                    if (!inner.TryReadOctetString(out var authBytes) || inner.HasData)
                        return false;
                    authInfo = authBytes.ToArray();
                    break;

                case 3: // pubKeyAuth [3] OCTET STRING
                    if (!inner.TryReadOctetString(out var pubBytes) || inner.HasData)
                        return false;
                    pubKeyAuth = pubBytes.ToArray();
                    break;

                case 4: // errorCode [4] INTEGER
                    if (!inner.TryReadInt32(out int errVal) || inner.HasData)
                        return false;
                    errorCode = unchecked((uint)errVal);
                    break;

                case 5: // clientNonce [5] OCTET STRING
                    if (!inner.TryReadOctetString(out var nonceBytes) || inner.HasData)
                        return false;
                    clientNonce = nonceBytes.ToArray();
                    break;

                default:
                    // Ignore unknown future CredSSP extensions safely.
                    break;
            }
        }

        if (version is null)
            return false;

        message = new TsRequestMessage(version.Value, negoToken, authInfo, pubKeyAuth, errorCode, clientNonce);
        return true;
    }

    private static async Task<(TsRequestMessage Message, int Buffered)> ReadTsRequestAsync(
        VmConnectTransport transport,
        byte[] scratch,
        int buffered,
        IHvRdpPacketTap? packetTap,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            if (Asn1DerReader.TryMeasureOuterFrame(scratch.AsSpan(0, buffered), CredSspMaxPduBytes, out int frameLen, out bool malformed))
            {
                ReadOnlySpan<byte> pdu = scratch.AsSpan(0, frameLen);
                packetTap?.OnPacket(HvRdpPacketDirection.Inbound, HvRdpPacketLayer.Transport, "CREDSSP_TSREQUEST", pdu);

                if (!TryDecodeTsRequest(pdu, out TsRequestMessage decoded))
                {
                    throw new HvRdpProtocolException(
                        HvRdpErrorCode.CredSspAuthenticationFailed,
                        "Failed to decode inbound CredSSP TSRequest ASN.1 DER structure.");
                }

                int remaining = buffered - frameLen;
                if (remaining > 0)
                    scratch.AsSpan(frameLen, remaining).CopyTo(scratch);
                return (decoded, remaining);
            }

            if (malformed || buffered >= scratch.Length)
            {
                throw new HvRdpProtocolException(
                    HvRdpErrorCode.CredSspAuthenticationFailed,
                    "Malformed or oversized inbound CredSSP TSRequest ASN.1 frame.");
            }

            int read = await transport.ReadAsync(scratch.AsMemory(buffered), cancellationToken).ConfigureAwait(false);
            if (read <= 0)
            {
                throw new HvRdpProtocolException(
                    HvRdpErrorCode.CredSspAuthenticationFailed,
                    "VMMS closed TLS connection during CredSSP authentication.");
            }
            buffered += read;
        }
    }
}

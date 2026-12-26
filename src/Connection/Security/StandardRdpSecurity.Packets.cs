using System.Buffers.Binary;
using System.Security.Cryptography;
using HvRDP.Protocol;

namespace HvRDP.Security;

internal sealed partial class StandardRdpSecurity
{
    public byte[] WrapSlowPathPayload(ushort secFlags, ReadOnlySpan<byte> clearPayload)
    {
        ushort flags = (ushort)(secFlags | RdpActivationAndPdu.SecEncrypt | (_useSaltedChecksum ? RdpActivationAndPdu.SecSecureChecksum : 0));
        byte[] packet = new byte[12 + clearPayload.Length];
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(0, 2), flags);
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(2, 2), 0);
        clearPayload.CopyTo(packet.AsSpan(12));

        lock (_encryptGate)
        {
            if (_useSaltedChecksum)
                ComputeSaltedMacSignature(clearPayload, _encryptChecksumUseCount, packet.AsSpan(4, 8));
            else
                ComputeMacSignature(clearPayload, packet.AsSpan(4, 8));

            EncryptInPlaceLocked(packet.AsSpan(12));
        }

        return packet;
    }

    public bool TryUnwrapSlowPathPayload(ref ReadOnlySpan<byte> payload, bool expectSecurityHeader, out ushort secFlags)
    {
        secFlags = 0;

        // Under ENCRYPTION_LEVEL_LOW (1), server -> client traffic carries no security header after licensing completes.
        if (_encryptionLevel < EncryptionLevelClientCompatible && !expectSecurityHeader)
            return true;

        if (payload.Length < 4)
            return false;

        secFlags = BinaryPrimitives.ReadUInt16LittleEndian(payload[0..2]);
        if ((secFlags & RdpActivationAndPdu.SecEncrypt) == 0)
        {
            // Unencrypted licensing or message-channel control packet (e.g. ERROR_ALERT / SEC_HEARTBEAT)
            // is permitted when an explicit security header is expected.
            ushort allowedUnencryptedFlags = (ushort)(
                RdpActivationAndPdu.SecLicensePkt |
                RdpActivationAndPdu.SecLicenseEncryptCs |
                (expectSecurityHeader
                    ? (RdpActivationAndPdu.SecHeartbeat | RdpActivationAndPdu.SecAutodetectReq | RdpActivationAndPdu.SecAutodetectRsp)
                    : 0));
            if (_encryptionLevel >= EncryptionLevelClientCompatible &&
                (secFlags & allowedUnencryptedFlags) == 0)
            {
                return false;
            }

            payload = payload[4..];
            return true;
        }

        if (payload.Length < 12)
            return false;

        ReadOnlySpan<byte> receivedMac = payload.Slice(4, 8);
        byte[] clearCopy = payload[12..].ToArray();
        Span<byte> expectedMac = stackalloc byte[8];

        lock (_decryptGate)
        {
            uint checksumCount = _decryptChecksumUseCount;
            DecryptInPlaceLocked(clearCopy);

            if ((secFlags & RdpActivationAndPdu.SecSecureChecksum) != 0)
                ComputeSaltedMacSignature(clearCopy, checksumCount, expectedMac);
            else
                ComputeMacSignature(clearCopy, expectedMac);
        }

        if (!CryptographicOperations.FixedTimeEquals(receivedMac, expectedMac))
            return false;

        payload = clearCopy;
        return true;
    }

    public byte[] WrapFastPathInput(byte numEvents, ReadOnlySpan<byte> clearEvents)
    {
        byte fpFlags = (byte)(0x02 | (_useSaltedChecksum ? 0x01 : 0));
        int extraNumEventsByte = numEvents > 15 ? 1 : 0;
        byte headerEventsField = numEvents <= 15 ? numEvents : (byte)0;

        int bodyAfterLen = 8 + extraNumEventsByte + clearEvents.Length;
        int hdrLen = (2 + bodyAfterLen <= 0x7F) ? 2 : 3;
        int totalLen = hdrLen + bodyAfterLen;

        byte[] pdu = new byte[totalLen];
        pdu[0] = (byte)((fpFlags << 6) | (headerEventsField << 2));
        if (hdrLen == 2)
        {
            pdu[1] = (byte)totalLen;
        }
        else
        {
            BinaryPrimitives.WriteUInt16BigEndian(pdu.AsSpan(1, 2), (ushort)(0x8000 | totalLen));
        }

        if (extraNumEventsByte != 0)
            pdu[hdrLen + 8] = numEvents;

        int cipherOffset = hdrLen + 8 + extraNumEventsByte;
        clearEvents.CopyTo(pdu.AsSpan(cipherOffset));

        lock (_encryptGate)
        {
            if (_useSaltedChecksum)
                ComputeSaltedMacSignature(clearEvents, _encryptChecksumUseCount, pdu.AsSpan(hdrLen, 8));
            else
                ComputeMacSignature(clearEvents, pdu.AsSpan(hdrLen, 8));

            EncryptInPlaceLocked(pdu.AsSpan(cipherOffset));
        }

        return pdu;
    }

    public bool TryUnwrapFastPathOutput(byte encryptionFlags, ref ReadOnlySpan<byte> payload)
    {
        if ((encryptionFlags & 0x02) == 0)
            return true;

        if (payload.Length < 8)
            return false;

        ReadOnlySpan<byte> receivedMac = payload[..8];
        byte[] clearCopy = payload[8..].ToArray();
        Span<byte> expectedMac = stackalloc byte[8];

        lock (_decryptGate)
        {
            uint checksumCount = _decryptChecksumUseCount;
            DecryptInPlaceLocked(clearCopy);

            if ((encryptionFlags & 0x01) != 0)
                ComputeSaltedMacSignature(clearCopy, checksumCount, expectedMac);
            else
                ComputeMacSignature(clearCopy, expectedMac);
        }

        if (!CryptographicOperations.FixedTimeEquals(receivedMac, expectedMac))
            return false;

        payload = clearCopy;
        return true;
    }
}

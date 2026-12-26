using System.Buffers.Binary;
using System.Security.Cryptography;
using HvRDP.Protocol;

namespace HvRDP.Security;

internal sealed partial class StandardRdpSecurity
{
    public byte[] WrapSlowPathPayload(ushort secFlags, ReadOnlySpan<byte> clearPayload)
    {
        byte[] buffer = new byte[12 + clearPayload.Length];
        WrapSlowPathPayload(secFlags, clearPayload, buffer);
        return buffer;
    }

    public int WrapSlowPathPayload(ushort secFlags, ReadOnlySpan<byte> clearPayload, Span<byte> destination)
    {
        ushort flags = (ushort)(secFlags | SecurityHeader.SecEncrypt | (_useSaltedChecksum ? SecurityHeader.SecSecureChecksum : 0));
        var packet = destination[..(12 + clearPayload.Length)];
        BinaryPrimitives.WriteUInt16LittleEndian(packet.Slice(0, 2), flags);
        BinaryPrimitives.WriteUInt16LittleEndian(packet.Slice(2, 2), 0);
        clearPayload.CopyTo(packet.Slice(12));

        lock (_encryptGate)
        {
            if (_useSaltedChecksum)
                ComputeSaltedMacSignature(clearPayload, _encryptChecksumUseCount, packet.Slice(4, 8));
            else
                ComputeMacSignature(clearPayload, packet.Slice(4, 8));

            EncryptInPlaceLocked(packet.Slice(12));
        }

        return packet.Length;
    }

    private byte[] _receive = [];

    private Memory<byte> ReceiveBuffer(int length)
    {
        if (_receive.Length < length) _receive = new byte[Math.Max(65536, length)];
        return _receive.AsMemory(0, length);
    }

    public bool TryReadSlowSpan(ref ReadOnlySpan<byte> packet, bool expectHeader, out ushort flags)
        => UnwrapSlow(ref packet, expectHeader, out flags, ReceiveBuffer(packet.Length));

    public bool TryReadSlowPath(ref ReadOnlyMemory<byte> packet, bool expectHeader, out ushort flags)
    {
        var span = packet.Span;
        var scratch = ReceiveBuffer(span.Length);
        if (!UnwrapSlow(ref span, expectHeader, out flags, scratch)) return false;
        packet = (flags & SecurityHeader.SecEncrypt) != 0 ? scratch[..span.Length] : packet[^span.Length..];
        return true;
    }

    public bool TryUnwrapSlowPathPayload(ref ReadOnlySpan<byte> payload, bool expectSecurityHeader, out ushort secFlags)
        => UnwrapSlow(ref payload, expectSecurityHeader, out secFlags, default);

    private bool UnwrapSlow(ref ReadOnlySpan<byte> payload, bool expectSecurityHeader, out ushort secFlags, Memory<byte> scratch)
    {
        secFlags = 0;

        // Under ENCRYPTION_LEVEL_LOW (1), server -> client traffic carries no security header after licensing completes.
        if (_encryptionLevel < EncryptionLevelClientCompatible && !expectSecurityHeader)
            return true;

        if (payload.Length < 4)
            return false;

        secFlags = BinaryPrimitives.ReadUInt16LittleEndian(payload[0..2]);
        if ((secFlags & SecurityHeader.SecEncrypt) == 0)
        {
            // Unencrypted licensing or message-channel control packet (e.g. ERROR_ALERT / SEC_HEARTBEAT)
            // is permitted when an explicit security header is expected.
            ushort allowedUnencryptedFlags = (ushort)(
                SecurityHeader.SecLicensePkt |
                SecurityHeader.SecLicenseEncryptCs |
                (expectSecurityHeader
                    ? (SecurityHeader.SecHeartbeat | SecurityHeader.SecAutodetectReq | SecurityHeader.SecAutodetectRsp)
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
        var clearCopy = scratch.IsEmpty ? new byte[payload.Length - 12] : scratch.Span[..(payload.Length - 12)];
        payload[12..].CopyTo(clearCopy);
        Span<byte> expectedMac = stackalloc byte[8];

        lock (_decryptGate)
        {
            uint checksumCount = _decryptChecksumUseCount;
            DecryptInPlaceLocked(clearCopy);

            if ((secFlags & SecurityHeader.SecSecureChecksum) != 0)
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
        int body = 8 + (numEvents > 15 ? 1 : 0) + clearEvents.Length;
        int total = body + (2 + body <= 0x7F ? 2 : 3);
        if (total > 0x7FFF)
            throw new ArgumentOutOfRangeException(nameof(clearEvents), total, "Fast-Path frame length cannot exceed 32767 bytes.");
        byte[] buffer = new byte[total];
        WrapFastPathInput(numEvents, clearEvents, buffer);
        return buffer;
    }

    public int WrapFastPathInput(byte numEvents, ReadOnlySpan<byte> clearEvents, Span<byte> destination)
    {
        byte fpFlags = (byte)(0x02 | (_useSaltedChecksum ? 0x01 : 0));
        int extraNumEventsByte = numEvents > 15 ? 1 : 0;
        byte headerEventsField = numEvents <= 15 ? numEvents : (byte)0;

        int bodyAfterLen = 8 + extraNumEventsByte + clearEvents.Length;
        int hdrLen = (2 + bodyAfterLen <= 0x7F) ? 2 : 3;
        int totalLen = hdrLen + bodyAfterLen;
        if (totalLen > 0x7FFF)
            throw new ArgumentOutOfRangeException(nameof(clearEvents), totalLen, "Fast-Path frame length cannot exceed 32767 bytes.");

        var pdu = destination[..totalLen];
        pdu[0] = (byte)((fpFlags << 6) | (headerEventsField << 2));
        if (hdrLen == 2)
        {
            pdu[1] = (byte)totalLen;
        }
        else
        {
            BinaryPrimitives.WriteUInt16BigEndian(pdu.Slice(1, 2), (ushort)(0x8000 | totalLen));
        }

        if (extraNumEventsByte != 0)
            pdu[hdrLen + 8] = numEvents;

        int cipherOffset = hdrLen + 8 + extraNumEventsByte;
        clearEvents.CopyTo(pdu.Slice(cipherOffset));

        lock (_encryptGate)
        {
            if (_useSaltedChecksum)
                ComputeSaltedMacSignature(clearEvents, _encryptChecksumUseCount, pdu.Slice(hdrLen, 8));
            else
                ComputeMacSignature(clearEvents, pdu.Slice(hdrLen, 8));

            EncryptInPlaceLocked(pdu.Slice(cipherOffset));
        }

        return totalLen;
    }

    public bool TryReadFastPath(byte flags, ref ReadOnlyMemory<byte> packet)
    {
        if ((flags & 2) == 0) return _encryptionLevel < EncryptionLevelClientCompatible;
        var span = packet.Span;
        var scratch = ReceiveBuffer(span.Length);
        if (!UnwrapFast(flags, ref span, scratch)) return false;
        packet = scratch[..span.Length];
        return true;
    }

    public bool TryUnwrapFastPathOutput(byte encryptionFlags, ref ReadOnlySpan<byte> payload)
        => UnwrapFast(encryptionFlags, ref payload, default);

    private bool UnwrapFast(byte encryptionFlags, ref ReadOnlySpan<byte> payload, Memory<byte> scratch)
    {
        if ((encryptionFlags & 0x02) == 0)
            return _encryptionLevel < EncryptionLevelClientCompatible;

        if (payload.Length < 8)
            return false;

        ReadOnlySpan<byte> receivedMac = payload[..8];
        var clearCopy = scratch.IsEmpty ? new byte[payload.Length - 8] : scratch.Span[..(payload.Length - 8)];
        payload[8..].CopyTo(clearCopy);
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

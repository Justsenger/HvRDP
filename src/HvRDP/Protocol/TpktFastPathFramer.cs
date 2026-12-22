using System.Buffers.Binary;

namespace HvRDP.Protocol;

internal enum FramedPduKind : byte
{
    Tpkt = 1,
    FastPath = 2,
}

internal readonly record struct FramedPduHeader(
    FramedPduKind Kind,
    int TotalLength,
    int HeaderLength,
    byte FirstByte);

/// <summary>
/// Sans-I/O stream framer separating X.224/MCS TPKT packets (<c>0x03</c>) from FastPath packets
/// while enforcing <see cref="HvRdpLimits.MaxPduBytes"/> (<c>16 MiB</c>).
/// </summary>
internal static class TpktFastPathFramer
{
    public static bool TryInspectFrame(
        ReadOnlySpan<byte> buffer,
        out FramedPduHeader header,
        out HvRdpErrorCode fatalError,
        out string? errorMessage)
    {
        header = default;
        fatalError = HvRdpErrorCode.None;
        errorMessage = null;

        if (buffer.Length < 2)
            return false;

        byte actionByte = buffer[0];
        if (actionByte == 0x03)
        {
            if (buffer.Length < 4)
                return false;

            int tpktLength = BinaryPrimitives.ReadUInt16BigEndian(buffer[2..4]);
            if (tpktLength < 4)
            {
                fatalError = HvRdpErrorCode.ProtocolViolation;
                errorMessage = $"Malformed TPKT header length {tpktLength} (< 4).";
                return false;
            }

            if (tpktLength > HvRdpLimits.MaxPduBytes)
            {
                fatalError = HvRdpErrorCode.QuotaExceeded;
                errorMessage = $"TPKT length {tpktLength} exceeds quota {HvRdpLimits.MaxPduBytes}.";
                return false;
            }

            if (buffer.Length < tpktLength)
                return false;

            header = new FramedPduHeader(FramedPduKind.Tpkt, tpktLength, 4, actionByte);
            return true;
        }

        // FastPath action field (low 2 bits) must be FASTPATH_OUTPUT_ACTION_FASTPATH (0x00).
        if ((actionByte & 0x03) != 0)
        {
            fatalError = HvRdpErrorCode.ProtocolViolation;
            errorMessage = $"Invalid PDU action header byte 0x{actionByte:X2} (neither TPKT 0x03 nor FastPath).";
            return false;
        }

        byte len1 = buffer[1];
        int fpTotalLength;
        int fpHeaderLength;
        if ((len1 & 0x80) != 0)
        {
            if (buffer.Length < 3)
                return false;

            fpTotalLength = ((len1 & 0x7F) << 8) | buffer[2];
            fpHeaderLength = 3;
        }
        else
        {
            fpTotalLength = len1;
            fpHeaderLength = 2;
        }

        if (fpTotalLength < fpHeaderLength)
        {
            fatalError = HvRdpErrorCode.ProtocolViolation;
            errorMessage = $"Malformed FastPath PDU length {fpTotalLength} (< header {fpHeaderLength}).";
            return false;
        }

        if (fpTotalLength > HvRdpLimits.MaxPduBytes)
        {
            fatalError = HvRdpErrorCode.QuotaExceeded;
            errorMessage = $"FastPath PDU length {fpTotalLength} exceeds quota {HvRdpLimits.MaxPduBytes}.";
            return false;
        }

        if (buffer.Length < fpTotalLength)
            return false;

        header = new FramedPduHeader(FramedPduKind.FastPath, fpTotalLength, fpHeaderLength, actionByte);
        return true;
    }

    public static void WriteTpktHeader(Span<byte> destination, int totalLength)
    {
        if (totalLength is < 4 or > ushort.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(totalLength), totalLength, "TPKT length must be in [4..65535].");

        destination[0] = 0x03;
        destination[1] = 0x00;
        BinaryPrimitives.WriteUInt16BigEndian(destination[2..4], (ushort)totalLength);
    }

    public static byte[] WrapX224DataTpkt(ReadOnlySpan<byte> x224Payload)
    {
        int totalLen = checked(7 + x224Payload.Length);
        if (totalLen > ushort.MaxValue)
            throw new HvRdpProtocolException(HvRdpErrorCode.QuotaExceeded, $"Outbound TPKT size {totalLen} exceeds 65535.");

        byte[] pdu = new byte[totalLen];
        WriteTpktHeader(pdu, totalLen);
        pdu[4] = 0x02; // X.224 Data TPDU LI = 2
        pdu[5] = 0xF0; // DT = 0xF0
        pdu[6] = 0x80; // EOT = 0x80
        x224Payload.CopyTo(pdu.AsSpan(7));
        return pdu;
    }

    public static bool TryUnwrapX224DataTpkt(ReadOnlySpan<byte> tpktFrame, out ReadOnlySpan<byte> mcsPayload)
    {
        mcsPayload = default;
        if (tpktFrame.Length < 7 || tpktFrame[0] != 0x03)
            return false;

        ushort tpktLen = BinaryPrimitives.ReadUInt16BigEndian(tpktFrame[2..4]);
        if (tpktLen != tpktFrame.Length)
            return false;

        byte li = tpktFrame[4];
        byte tpduCode = (byte)(tpktFrame[5] & 0xF0);
        if (tpduCode != 0xF0 || li < 2 || 5 + li > tpktFrame.Length)
            return false;

        mcsPayload = tpktFrame[(5 + li)..];
        return true;
    }
}

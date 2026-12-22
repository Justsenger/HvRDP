using System.Buffers;

namespace HvRDP.Security;

/// <summary>
/// Minimal zero-reflection, bounds-checked ASN.1 DER/BER reader and writer for CredSSP (<c>MS-CSSP</c>)
/// and X.509 / MCS protocol structures. Never throws index exceptions on malformed inputs.
/// </summary>
internal ref struct Asn1DerReader
{
    private ReadOnlySpan<byte> _span;

    public Asn1DerReader(ReadOnlySpan<byte> span)
    {
        _span = span;
    }

    public readonly bool HasData => !_span.IsEmpty;
    public readonly int Remaining => _span.Length;
    public readonly ReadOnlySpan<byte> RemainingSpan => _span;

    public readonly bool TryPeekTag(out byte tag)
    {
        if (_span.IsEmpty)
        {
            tag = 0;
            return false;
        }
        tag = _span[0];
        return true;
    }

    /// <summary>
    /// Inspects <paramref name="buffer"/> to determine if a complete outer ASN.1 TLV is available.
    /// Returns <c>false</c> with <paramref name="malformed"/> = <c>false</c> when more bytes are needed.
    /// </summary>
    public static bool TryMeasureOuterFrame(ReadOnlySpan<byte> buffer, int maxAllowedBytes, out int frameLength, out bool malformed)
    {
        frameLength = 0;
        malformed = false;

        if (buffer.Length < 2)
            return false;

        byte firstLen = buffer[1];
        if ((firstLen & 0x80) == 0)
        {
            int total = 2 + firstLen;
            if (total > maxAllowedBytes)
            {
                malformed = true;
                return false;
            }
            if (buffer.Length < total)
                return false;

            frameLength = total;
            return true;
        }

        int numOctets = firstLen & 0x7F;
        if (numOctets is 0 or > 4)
        {
            malformed = true;
            return false;
        }

        if (buffer.Length < 2 + numOctets)
            return false;

        uint contentLen = 0;
        for (int i = 0; i < numOctets; i++)
        {
            contentLen = (contentLen << 8) | buffer[2 + i];
        }

        long totalLong = 2L + numOctets + contentLen;
        if (totalLong > maxAllowedBytes || totalLong > int.MaxValue)
        {
            malformed = true;
            return false;
        }

        if (buffer.Length < (int)totalLong)
            return false;

        frameLength = (int)totalLong;
        return true;
    }

    public bool TryReadTagAndValue(out byte tag, out ReadOnlySpan<byte> content)
    {
        tag = 0;
        content = default;

        if (_span.Length < 2)
            return false;

        byte readTag = _span[0];
        byte lenByte = _span[1];
        int headerLen;
        int valueLen;

        if ((lenByte & 0x80) == 0)
        {
            headerLen = 2;
            valueLen = lenByte;
        }
        else
        {
            int count = lenByte & 0x7F;
            if (count is 0 or > 4 || _span.Length < 2 + count)
                return false;

            uint acc = 0;
            for (int i = 0; i < count; i++)
            {
                acc = (acc << 8) | _span[2 + i];
            }

            if (acc > int.MaxValue - (2 + count))
                return false;

            headerLen = 2 + count;
            valueLen = (int)acc;
        }

        if (_span.Length - headerLen < valueLen)
            return false;

        tag = readTag;
        content = _span.Slice(headerLen, valueLen);
        _span = _span[(headerLen + valueLen)..];
        return true;
    }

    public bool TryReadExpectedTag(byte expectedTag, out ReadOnlySpan<byte> content)
    {
        var copy = _span;
        if (!TryReadTagAndValue(out byte actual, out content) || actual != expectedTag)
        {
            _span = copy;
            content = default;
            return false;
        }
        return true;
    }

    public bool TryReadSequence(out Asn1DerReader sequenceReader)
    {
        if (!TryReadExpectedTag(0x30, out var body))
        {
            sequenceReader = default;
            return false;
        }
        sequenceReader = new Asn1DerReader(body);
        return true;
    }

    public bool TryReadContextExplicit(int contextTagNumber, out Asn1DerReader innerReader)
    {
        if (contextTagNumber is < 0 or > 30)
        {
            innerReader = default;
            return false;
        }
        byte expected = (byte)(0xA0 | contextTagNumber);
        if (!TryReadExpectedTag(expected, out var body))
        {
            innerReader = default;
            return false;
        }
        innerReader = new Asn1DerReader(body);
        return true;
    }

    public bool TryReadInt32(out int value)
    {
        value = 0;
        if (!TryReadExpectedTag(0x02, out var bytes) || bytes.IsEmpty || bytes.Length > 4)
            return false;

        int acc = (bytes[0] & 0x80) != 0 ? -1 : 0;
        for (int i = 0; i < bytes.Length; i++)
        {
            acc = (acc << 8) | bytes[i];
        }
        value = acc;
        return true;
    }

    public bool TryReadOctetString(out ReadOnlySpan<byte> octets)
        => TryReadExpectedTag(0x04, out octets);
}

internal static class Asn1DerWriter
{
    public static byte[] EncodeTlv(byte tag, ReadOnlySpan<byte> content)
    {
        int lenSize = GetLengthEncodingByteCount(content.Length);
        byte[] result = new byte[1 + lenSize + content.Length];
        result[0] = tag;
        WriteLength(result.AsSpan(1, lenSize), content.Length);
        content.CopyTo(result.AsSpan(1 + lenSize));
        return result;
    }

    public static void WriteTlv(IBufferWriter<byte> writer, byte tag, ReadOnlySpan<byte> content)
    {
        int lenSize = GetLengthEncodingByteCount(content.Length);
        Span<byte> dest = writer.GetSpan(1 + lenSize + content.Length);
        dest[0] = tag;
        WriteLength(dest.Slice(1, lenSize), content.Length);
        content.CopyTo(dest[(1 + lenSize)..]);
        writer.Advance(1 + lenSize + content.Length);
    }

    public static byte[] EncodeInteger(int value)
    {
        Span<byte> tmp = stackalloc byte[4];
        int count;
        if (value is >= -128 and <= 127)
        {
            tmp[0] = (byte)value;
            count = 1;
        }
        else if (value is >= -32768 and <= 32767)
        {
            tmp[0] = (byte)(value >> 8);
            tmp[1] = (byte)value;
            count = 2;
        }
        else if (value is >= -8388608 and <= 8388607)
        {
            tmp[0] = (byte)(value >> 16);
            tmp[1] = (byte)(value >> 8);
            tmp[2] = (byte)value;
            count = 3;
        }
        else
        {
            tmp[0] = (byte)(value >> 24);
            tmp[1] = (byte)(value >> 16);
            tmp[2] = (byte)(value >> 8);
            tmp[3] = (byte)value;
            count = 4;
        }
        return EncodeTlv(0x02, tmp[..count]);
    }

    public static byte[] EncodeOctetString(ReadOnlySpan<byte> octets)
        => EncodeTlv(0x04, octets);

    public static byte[] EncodeContextExplicit(int contextTagNumber, ReadOnlySpan<byte> innerDer)
        => EncodeTlv((byte)(0xA0 | (contextTagNumber & 0x1F)), innerDer);

    public static byte[] EncodeSequence(params ReadOnlySpan<byte[]> elements)
    {
        int total = 0;
        for (int i = 0; i < elements.Length; i++)
            total = checked(total + elements[i].Length);

        int lenSize = GetLengthEncodingByteCount(total);
        byte[] output = new byte[1 + lenSize + total];
        output[0] = 0x30;
        WriteLength(output.AsSpan(1, lenSize), total);
        int pos = 1 + lenSize;
        for (int i = 0; i < elements.Length; i++)
        {
            elements[i].CopyTo(output.AsSpan(pos));
            pos += elements[i].Length;
        }
        return output;
    }

    public static int GetLengthEncodingByteCount(int length)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        if (length < 0x80)
            return 1;
        if (length <= 0xFF)
            return 2;
        if (length <= 0xFFFF)
            return 3;
        if (length <= 0xFFFFFF)
            return 4;
        return 5;
    }

    public static void WriteLength(Span<byte> destination, int length)
    {
        if (length < 0x80)
        {
            destination[0] = (byte)length;
        }
        else if (length <= 0xFF)
        {
            destination[0] = 0x81;
            destination[1] = (byte)length;
        }
        else if (length <= 0xFFFF)
        {
            destination[0] = 0x82;
            destination[1] = (byte)(length >> 8);
            destination[2] = (byte)length;
        }
        else if (length <= 0xFFFFFF)
        {
            destination[0] = 0x83;
            destination[1] = (byte)(length >> 16);
            destination[2] = (byte)(length >> 8);
            destination[3] = (byte)length;
        }
        else
        {
            destination[0] = 0x84;
            destination[1] = (byte)(length >> 24);
            destination[2] = (byte)(length >> 16);
            destination[3] = (byte)(length >> 8);
            destination[4] = (byte)length;
        }
    }
}

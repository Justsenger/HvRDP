namespace HvRDP.Security;

/// <summary>
/// Minimal zero-reflection, bounds-checked ASN.1 DER/BER reader and writer for CredSSP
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
            if (count is 0 or > 4 || _span.Length < 2 + count || _span[2] == 0)
                return false;

            uint acc = 0;
            for (int i = 0; i < count; i++)
            {
                acc = (acc << 8) | _span[2 + i];
            }

            if (acc < 128 || acc > int.MaxValue - (2 + count))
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
        if (bytes.Length > 1 && ((bytes[0] == 0x00 && (bytes[1] & 0x80) == 0) || (bytes[0] == 0xFF && (bytes[1] & 0x80) != 0)))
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

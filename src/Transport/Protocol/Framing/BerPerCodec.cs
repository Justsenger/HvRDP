using System.Buffers;
using System.Buffers.Binary;

namespace HvRDP.Protocol;

/// <summary>
/// Sans-I/O ITU-T X.690 BER &amp; X.691 PER helpers for T.125 MCS and T.124 GCC framing.
/// </summary>
internal static class BerPerCodec
{
    public static bool TryReadBerTagAndLength(
        ref ReadOnlySpan<byte> span,
        int expectedFirstTagByte,
        int? expectedSecondTagByte,
        out int length)
    {
        length = 0;
        var s = span;
        if (s.IsEmpty || s[0] != expectedFirstTagByte)
            return false;
        s = s[1..];

        if (expectedSecondTagByte is int second)
        {
            if (s.IsEmpty || s[0] != second)
                return false;
            s = s[1..];
        }

        if (s.IsEmpty)
            return false;

        byte len0 = s[0];
        s = s[1..];
        if ((len0 & 0x80) == 0)
        {
            if (s.Length < len0)
                return false;
            length = len0;
            span = s;
            return true;
        }

        int numBytes = len0 & 0x7F;
        if (numBytes is 0 or > 4 || s.Length < numBytes)
            return false;

        uint acc = 0;
        for (int i = 0; i < numBytes; i++)
            acc = (acc << 8) | s[i];

        s = s[numBytes..];
        if (acc > (uint)s.Length)
            return false;

        length = (int)acc;
        span = s;
        return true;
    }

    public static bool TryReadBerApplicationTag(ref ReadOnlySpan<byte> span, byte appTag, out ReadOnlySpan<byte> content)
    {
        content = default;
        var s = span;
        int? second = appTag > 30 ? appTag : null;
        int first = appTag > 30 ? 0x7F : (0x60 | appTag);
        if (!TryReadBerTagAndLength(ref s, first, second, out int len))
            return false;

        content = s[..len];
        span = s[len..];
        return true;
    }

    public static bool TryReadBerSequence(ref ReadOnlySpan<byte> span, out ReadOnlySpan<byte> content)
    {
        content = default;
        var s = span;
        if (!TryReadBerTagAndLength(ref s, 0x30, null, out int len))
            return false;

        content = s[..len];
        span = s[len..];
        return true;
    }

    public static bool TryReadBerOctetString(ref ReadOnlySpan<byte> span, out ReadOnlySpan<byte> content)
    {
        content = default;
        var s = span;
        if (!TryReadBerTagAndLength(ref s, 0x04, null, out int len))
            return false;

        content = s[..len];
        span = s[len..];
        return true;
    }

    public static bool TryReadBerEnumerated(ref ReadOnlySpan<byte> span, out byte value)
    {
        value = 0;
        var s = span;
        if (!TryReadBerTagAndLength(ref s, 0x0A, null, out int len) || len != 1)
            return false;

        value = s[0];
        span = s[1..];
        return true;
    }

    public static bool TryReadBerInteger(ref ReadOnlySpan<byte> span, out uint value)
    {
        value = 0;
        var s = span;
        if (!TryReadBerTagAndLength(ref s, 0x02, null, out int len) || len is < 1 or > 5)
            return false;

        ulong acc = 0;
        for (int i = 0; i < len; i++)
            acc = (acc << 8) | s[i];

        if (acc > uint.MaxValue)
            return false;

        value = (uint)acc;
        span = s[len..];
        return true;
    }

    public static void WriteBerLength(IBufferWriter<byte> writer, int length)
    {
        if (length < 0x80)
        {
            var d = writer.GetSpan(1);
            d[0] = (byte)length;
            writer.Advance(1);
        }
        else if (length <= 0xFF)
        {
            var d = writer.GetSpan(2);
            d[0] = 0x81;
            d[1] = (byte)length;
            writer.Advance(2);
        }
        else
        {
            var d = writer.GetSpan(3);
            d[0] = 0x82;
            BinaryPrimitives.WriteUInt16BigEndian(d[1..3], checked((ushort)length));
            writer.Advance(3);
        }
    }

    public static void WriteBerApplicationHeader(IBufferWriter<byte> writer, byte appTag, int contentLength)
    {
        if (appTag > 30)
        {
            var d = writer.GetSpan(2);
            d[0] = 0x7F;
            d[1] = appTag;
            writer.Advance(2);
        }
        else
        {
            var d = writer.GetSpan(1);
            d[0] = (byte)(0x60 | appTag);
            writer.Advance(1);
        }
        WriteBerLength(writer, contentLength);
    }

    public static void WriteBerOctetString(IBufferWriter<byte> writer, ReadOnlySpan<byte> octets)
    {
        var d = writer.GetSpan(1);
        d[0] = 0x04;
        writer.Advance(1);
        WriteBerLength(writer, octets.Length);
        if (!octets.IsEmpty)
        {
            var body = writer.GetSpan(octets.Length);
            octets.CopyTo(body);
            writer.Advance(octets.Length);
        }
    }

    public static void WriteBerBoolean(IBufferWriter<byte> writer, bool value)
    {
        var d = writer.GetSpan(3);
        d[0] = 0x01;
        d[1] = 0x01;
        d[2] = value ? (byte)0xFF : (byte)0x00;
        writer.Advance(3);
    }

    public static void WriteBerInteger(IBufferWriter<byte> writer, uint value)
    {
        Span<byte> buf = stackalloc byte[5];
        int len;
        if (value <= 0x7F)
        {
            buf[0] = (byte)value;
            len = 1;
        }
        else if (value <= 0xFF)
        {
            buf[0] = 0x00;
            buf[1] = (byte)value;
            len = 2;
        }
        else if (value <= 0x7FFF)
        {
            BinaryPrimitives.WriteUInt16BigEndian(buf[0..2], (ushort)value);
            len = 2;
        }
        else if (value <= 0xFFFF)
        {
            buf[0] = 0x00;
            BinaryPrimitives.WriteUInt16BigEndian(buf[1..3], (ushort)value);
            len = 3;
        }
        else if (value <= 0x7FFFFF)
        {
            buf[0] = (byte)(value >> 16);
            buf[1] = (byte)(value >> 8);
            buf[2] = (byte)value;
            len = 3;
        }
        else if (value <= 0x7FFFFFFF)
        {
            BinaryPrimitives.WriteUInt32BigEndian(buf[0..4], value);
            len = 4;
        }
        else
        {
            buf[0] = 0x00;
            BinaryPrimitives.WriteUInt32BigEndian(buf[1..5], value);
            len = 5;
        }

        var d = writer.GetSpan(2 + len);
        d[0] = 0x02;
        d[1] = (byte)len;
        buf[..len].CopyTo(d[2..]);
        writer.Advance(2 + len);
    }

    public static void WritePerLength(IBufferWriter<byte> writer, int length)
    {
        if (length <= 0x7F)
        {
            var d = writer.GetSpan(1);
            d[0] = (byte)length;
            writer.Advance(1);
        }
        else
        {
            if (length > 0x3FFF)
                throw new ArgumentOutOfRangeException(nameof(length), length, "PER 2-byte length cannot exceed 16383.");
            var d = writer.GetSpan(2);
            BinaryPrimitives.WriteUInt16BigEndian(d, (ushort)(0x8000 | length));
            writer.Advance(2);
        }
    }

    public static bool TryReadPerLength(ref ReadOnlySpan<byte> span, out ushort length)
    {
        length = 0;
        if (span.IsEmpty)
            return false;

        byte b0 = span[0];
        if ((b0 & 0x80) == 0)
        {
            length = b0;
            span = span[1..];
            return true;
        }

        if (span.Length < 2 || (b0 & 0xC0) == 0xC0)
            return false;

        length = (ushort)(((b0 & 0x3F) << 8) | span[1]);
        span = span[2..];
        return true;
    }

    public static bool TryReadPerInteger(ref ReadOnlySpan<byte> span, out uint value)
    {
        value = 0;
        var s = span;
        if (!TryReadPerLength(ref s, out ushort len) || s.Length < len)
            return false;

        if (len == 0)
        {
            value = 0;
        }
        else if (len == 1)
        {
            value = s[0];
        }
        else if (len == 2)
        {
            value = BinaryPrimitives.ReadUInt16BigEndian(s[..2]);
        }
        else if (len == 4)
        {
            value = BinaryPrimitives.ReadUInt32BigEndian(s[..4]);
        }
        else
        {
            return false;
        }

        span = s[len..];
        return true;
    }

    public static bool TryReadPerInteger16(ref ReadOnlySpan<byte> span, ushort min, out ushort value)
    {
        value = 0;
        if (span.Length < 2)
            return false;

        ushort raw = BinaryPrimitives.ReadUInt16BigEndian(span[..2]);
        if (raw > ushort.MaxValue - min)
            return false;

        value = (ushort)(raw + min);
        span = span[2..];
        return true;
    }

    public static void WritePerInteger16(IBufferWriter<byte> writer, ushort value, ushort min)
    {
        if (value < min)
            throw new ArgumentOutOfRangeException(nameof(value));

        var d = writer.GetSpan(2);
        BinaryPrimitives.WriteUInt16BigEndian(d, (ushort)(value - min));
        writer.Advance(2);
    }

    public static void WritePerInteger(IBufferWriter<byte> writer, uint value)
    {
        if (value <= 0xFF)
        {
            var d = writer.GetSpan(2);
            d[0] = 1;
            d[1] = (byte)value;
            writer.Advance(2);
        }
        else if (value <= 0xFFFF)
        {
            var d = writer.GetSpan(3);
            d[0] = 2;
            BinaryPrimitives.WriteUInt16BigEndian(d[1..3], (ushort)value);
            writer.Advance(3);
        }
        else
        {
            var d = writer.GetSpan(5);
            d[0] = 4;
            BinaryPrimitives.WriteUInt32BigEndian(d[1..5], value);
            writer.Advance(5);
        }
    }
}

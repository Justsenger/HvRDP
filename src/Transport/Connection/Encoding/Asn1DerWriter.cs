using System.Buffers;

namespace HvRDP.Security;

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

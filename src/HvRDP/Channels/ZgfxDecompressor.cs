using System.Buffers.Binary;

namespace HvRDP.Channels;

/// <summary>
/// Pure C# RDP8 ZGFX (<c>MS-RDPEGFX §3.1.8.1</c>) LZ77 + Huffman bitstream decompressor
/// with a persistent <c>2,500,000</c>-byte history ring buffer, reusable output slab (zero LOH GC pressure),
/// and strict <see cref="HvRdpLimits.MaxZgfxOutputBytes"/> (<c>64 MiB</c>) decompression bomb protection.
/// </summary>
internal sealed class ZgfxDecompressor
{
    public const byte DescriptorSingle = 0xE0;
    public const byte DescriptorMultipart = 0xE1;
    private const byte PacketCompressed = 0x20;

    private const int MaxSegmentOutputBytes = 65536;
    private const int HistoryBufferSize = 2_500_000;

    private readonly record struct ZgfxToken(
        byte PrefixLength,
        ushort PrefixCode,
        byte ValueBits,
        byte TokenType,
        uint ValueBase);

    private static readonly ZgfxToken[] TokenTable =
    [
        new(1, 0,   8,  0, 0),
        new(5, 17,  5,  1, 0),
        new(5, 18,  7,  1, 32),
        new(5, 19,  9,  1, 160),
        new(5, 20,  10, 1, 672),
        new(5, 21,  12, 1, 1696),
        new(5, 24,  0,  0, 0x00),
        new(5, 25,  0,  0, 0x01),
        new(6, 44,  14, 1, 5792),
        new(6, 45,  15, 1, 22176),
        new(6, 52,  0,  0, 0x02),
        new(6, 53,  0,  0, 0x03),
        new(6, 54,  0,  0, 0xFF),
        new(7, 92,  18, 1, 54944),
        new(7, 93,  20, 1, 317088),
        new(7, 110, 0,  0, 0x04),
        new(7, 111, 0,  0, 0x05),
        new(7, 112, 0,  0, 0x06),
        new(7, 113, 0,  0, 0x07),
        new(7, 114, 0,  0, 0x08),
        new(7, 115, 0,  0, 0x09),
        new(7, 116, 0,  0, 0x0A),
        new(7, 117, 0,  0, 0x0B),
        new(7, 118, 0,  0, 0x3A),
        new(7, 119, 0,  0, 0x3B),
        new(7, 120, 0,  0, 0x3C),
        new(7, 121, 0,  0, 0x3D),
        new(7, 122, 0,  0, 0x3E),
        new(7, 123, 0,  0, 0x3F),
        new(7, 124, 0,  0, 0x40),
        new(7, 125, 0,  0, 0x80),
        new(8, 188, 20, 1, 1365664),
        new(8, 189, 21, 1, 2414240),
        new(8, 252, 0,  0, 0x0C),
        new(8, 253, 0,  0, 0x38),
        new(8, 254, 0,  0, 0x39),
        new(8, 255, 0,  0, 0x66),
        new(9, 380, 22, 1, 4511392),
        new(9, 381, 23, 1, 8705696),
        new(9, 382, 24, 1, 17094304),
    ];

    private readonly byte[] _history = new byte[HistoryBufferSize];
    private readonly byte[] _segmentOutput = new byte[MaxSegmentOutputBytes];
    private byte[] _concatScratch = new byte[65536];
    private int _historyIndex;
    private int _historyFilled;

    public void Reset()
    {
        Array.Clear(_history);
        _historyIndex = 0;
        _historyFilled = 0;
    }

    public bool TryDecompress(ReadOnlySpan<byte> source, out ReadOnlySpan<byte> output)
    {
        output = default;
        if (source.IsEmpty)
            return false;

        byte descriptor = source[0];
        ReadOnlySpan<byte> s = source[1..];

        if (descriptor == DescriptorSingle)
        {
            if (s.Length > 0 && (s[0] & PacketCompressed) == 0)
            {
                if (s.Length - 1 > HvRdpLimits.MaxZgfxOutputBytes) return false;
                output = s[1..];
                HistoryRingWrite(output);
                return true;
            }
            if (!TryDecompressSegment(s, out int segBytes))
                return false;

            output = _segmentOutput.AsSpan(0, segBytes);
            return true;
        }

        if (descriptor == DescriptorMultipart)
        {
            if (s.Length < 6)
                return false;

            ushort segmentCount = BinaryPrimitives.ReadUInt16LittleEndian(s[0..2]);
            uint uncompressedSize = BinaryPrimitives.ReadUInt32LittleEndian(s[2..6]);
            s = s[6..];

            if (uncompressedSize > HvRdpLimits.MaxZgfxOutputBytes)
                return false;

            EnsureScratchCapacity((int)uncompressedSize);
            int used = 0;

            for (int seg = 0; seg < segmentCount; seg++)
            {
                if (s.Length < 4)
                    return false;

                uint segSize = BinaryPrimitives.ReadUInt32LittleEndian(s[0..4]);
                s = s[4..];

                if (segSize > (uint)s.Length)
                    return false;

                if (!TryDecompressSegment(s[..(int)segSize], out int segOutCount))
                    return false;

                s = s[(int)segSize..];

                if (segOutCount > (int)uncompressedSize - used)
                    return false;

                _segmentOutput.AsSpan(0, segOutCount).CopyTo(_concatScratch.AsSpan(used));
                used += segOutCount;
            }

            if (used != (int)uncompressedSize)
                return false;

            output = _concatScratch.AsSpan(0, used);
            return true;
        }

        return false;
    }

    private bool TryDecompressSegment(ReadOnlySpan<byte> segment, out int outputCount)
    {
        outputCount = 0;
        if (segment.Length < 1)
            return false;

        byte flags = segment[0];
        ReadOnlySpan<byte> payload = segment[1..];

        if ((flags & PacketCompressed) == 0)
        {
            if (payload.Length > MaxSegmentOutputBytes)
                return false;

            HistoryRingWrite(payload);
            payload.CopyTo(_segmentOutput);
            outputCount = payload.Length;
            return true;
        }

        if (payload.Length < 1)
            return false;

        byte unusedTrailingBits = payload[^1];
        int dataByteCount = payload.Length - 1;
        long totalBitsLong = 8L * dataByteCount - unusedTrailingBits;
        if (totalBitsLong < 0 || totalBitsLong > int.MaxValue)
            return false;

        var bitReader = new ZgfxBitReader(payload[..dataByteCount], (int)totalBitsLong);
        int outPos = 0;

        while (bitReader.BitsRemaining > 0)
        {
            uint haveBits = 0;
            uint inPrefix = 0;
            bool matchedToken = false;

            for (int opIndex = 0; opIndex < TokenTable.Length; opIndex++)
            {
                ZgfxToken tok = TokenTable[opIndex];
                while (haveBits < tok.PrefixLength)
                {
                    if (!bitReader.TryGetBits(1, out uint bit))
                        return false;
                    inPrefix = (inPrefix << 1) | bit;
                    haveBits++;
                }

                if (inPrefix != tok.PrefixCode)
                    continue;

                matchedToken = true;
                if (tok.TokenType == 0)
                {
                    // Literal token
                    if (!bitReader.TryGetBits(tok.ValueBits, out uint valBits))
                        return false;
                    if (outPos >= MaxSegmentOutputBytes)
                        return false;

                    byte literal = (byte)(tok.ValueBase + valBits);
                    _history[_historyIndex] = literal;
                    if (_historyFilled < HistoryBufferSize)
                        _historyFilled++;
                    if (++_historyIndex == HistoryBufferSize)
                        _historyIndex = 0;

                    _segmentOutput[outPos++] = literal;
                }
                else
                {
                    if (!bitReader.TryGetBits(tok.ValueBits, out uint distExtra))
                        return false;

                    uint distance = tok.ValueBase + distExtra;
                    if (distance != 0)
                    {
                        // LZ77 History Match
                        if (!bitReader.TryGetBits(1, out uint lenBit0))
                            return false;

                        uint matchCount;
                        if (lenBit0 == 0)
                        {
                            matchCount = 3;
                        }
                        else
                        {
                            matchCount = 4;
                            int extraBits = 2;
                            if (!bitReader.TryGetBits(1, out uint contBit))
                                return false;

                            while (contBit == 1)
                            {
                                if (extraBits >= 16)
                                    return false;
                                matchCount <<= 1;
                                extraBits++;
                                if (!bitReader.TryGetBits(1, out contBit))
                                    return false;
                            }

                            if (!bitReader.TryGetBits(extraBits, out uint lenExtra))
                                return false;
                            matchCount += lenExtra;
                        }

                        if (matchCount > (uint)(MaxSegmentOutputBytes - outPos))
                            return false;
                        if (distance > (uint)_historyFilled)
                            return false;

                        Span<byte> matchDest = _segmentOutput.AsSpan(outPos, (int)matchCount);
                        HistoryRingRead((int)distance, matchDest);
                        HistoryRingWrite(matchDest);
                        outPos += (int)matchCount;
                    }
                    else
                    {
                        // Unencoded byte run aligned to next byte boundary
                        if (!bitReader.TryGetBits(15, out uint rawCount))
                            return false;

                        bitReader.AlignToByte();
                        if (rawCount > (uint)(MaxSegmentOutputBytes - outPos))
                            return false;
                        if (!bitReader.TryReadAlignedBytes((int)rawCount, out ReadOnlySpan<byte> rawSlice))
                            return false;

                        rawSlice.CopyTo(_segmentOutput.AsSpan(outPos));
                        HistoryRingWrite(rawSlice);
                        outPos += (int)rawCount;
                    }
                }

                break;
            }

            if (!matchedToken)
                return false;
        }

        outputCount = outPos;
        return true;
    }

    private void HistoryRingWrite(ReadOnlySpan<byte> src)
    {
        if (src.IsEmpty)
            return;

        int count = src.Length;
        if (count >= HistoryBufferSize - _historyFilled)
            _historyFilled = HistoryBufferSize;
        else
            _historyFilled += count;

        if (count > HistoryBufferSize)
        {
            int residue = count - HistoryBufferSize;
            src = src[residue..];
            count = HistoryBufferSize;
            _historyIndex = (_historyIndex + residue) % HistoryBufferSize;
        }

        if (_historyIndex + count <= HistoryBufferSize)
        {
            src.CopyTo(_history.AsSpan(_historyIndex, count));
            _historyIndex += count;
            if (_historyIndex == HistoryBufferSize)
                _historyIndex = 0;
        }
        else
        {
            int front = HistoryBufferSize - _historyIndex;
            src[..front].CopyTo(_history.AsSpan(_historyIndex, front));
            src[front..].CopyTo(_history.AsSpan(0, count - front));
            _historyIndex = count - front;
        }
    }

    private void HistoryRingRead(int distance, Span<byte> dst)
    {
        int bytesLeft = dst.Length;
        int index = (_historyIndex + HistoryBufferSize - distance) % HistoryBufferSize;
        int firstChunk = Math.Min(bytesLeft, distance);

        if (index + firstChunk <= HistoryBufferSize)
        {
            _history.AsSpan(index, firstChunk).CopyTo(dst[..firstChunk]);
        }
        else
        {
            int front = HistoryBufferSize - index;
            _history.AsSpan(index, front).CopyTo(dst[..front]);
            _history.AsSpan(0, firstChunk - front).CopyTo(dst.Slice(front, firstChunk - front));
        }

        bytesLeft -= firstChunk;
        if (bytesLeft == 0)
            return;

        int written = firstChunk;
        int valid = firstChunk;
        while (bytesLeft > 0)
        {
            int copy = Math.Min(valid, bytesLeft);
            dst[..copy].CopyTo(dst.Slice(written, copy));
            written += copy;
            bytesLeft -= copy;
            valid <<= 1;
        }
    }

    private void EnsureScratchCapacity(int required)
    {
        if (_concatScratch.Length >= required)
            return;

        int next = Math.Min(HvRdpLimits.MaxZgfxOutputBytes, Math.Max(required, _concatScratch.Length * 2));
        _concatScratch = new byte[next];
    }

    private ref struct ZgfxBitReader
    {
        private readonly ReadOnlySpan<byte> _data;
        private int _bytePos;
        private int _bitsRemaining;
        private uint _bitAccum;
        private int _bitsInAccum;

        public ZgfxBitReader(ReadOnlySpan<byte> data, int totalBits)
        {
            _data = data;
            _bytePos = 0;
            _bitsRemaining = totalBits;
            _bitAccum = 0;
            _bitsInAccum = 0;
        }

        public readonly int BitsRemaining => _bitsRemaining;

        public bool TryGetBits(int nbits, out uint value)
        {
            value = 0;
            if (nbits == 0)
                return true;
            if (nbits < 0 || nbits > 25 || _bitsRemaining < nbits)
                return false;

            while (_bitsInAccum < nbits)
            {
                _bitAccum <<= 8;
                if (_bytePos < _data.Length)
                    _bitAccum += _data[_bytePos++];
                _bitsInAccum += 8;
            }

            _bitsRemaining -= nbits;
            _bitsInAccum -= nbits;
            value = _bitAccum >> _bitsInAccum;
            _bitAccum &= _bitsInAccum == 0 ? 0u : ((1u << _bitsInAccum) - 1u);
            return true;
        }

        public void AlignToByte()
        {
            _bitsRemaining -= _bitsInAccum;
            if (_bitsRemaining < 0)
                _bitsRemaining = 0;
            _bitsInAccum = 0;
            _bitAccum = 0;
        }

        public bool TryReadAlignedBytes(int count, out ReadOnlySpan<byte> slice)
        {
            slice = default;
            if (count < 0 || count > _bitsRemaining / 8 || _bytePos + count > _data.Length)
                return false;

            slice = _data.Slice(_bytePos, count);
            _bytePos += count;
            _bitsRemaining -= count * 8;
            return true;
        }
    }
}

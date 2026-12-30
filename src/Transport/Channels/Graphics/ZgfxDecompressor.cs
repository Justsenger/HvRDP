using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace HvRDP.Channels;

/// <summary>
/// RDP8 ZGFX LZ77 + Huffman bitstream decompressor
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

    private static readonly ZgfxToken[] s_tokenTable =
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

    private static readonly ZgfxToken[] s_prefix = BuildPrefixTable();

    private static ZgfxToken[] BuildPrefixTable()
    {
        var table = new ZgfxToken[512];
        foreach (var token in s_tokenTable)
        {
            int pad = 9 - token.PrefixLength;
            table.AsSpan(token.PrefixCode << pad, 1 << pad).Fill(token);
        }
        return table;
    }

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
            if (!TryDecompressSegment(s, _segmentOutput, out int segBytes))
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

                int capacity = Math.Min(MaxSegmentOutputBytes, (int)uncompressedSize - used);
                if (!TryDecompressSegment(s[..(int)segSize], _concatScratch.AsSpan(used, capacity), out int segOutCount))
                    return false;

                s = s[(int)segSize..];

                used += segOutCount;
            }

            if (used != (int)uncompressedSize)
                return false;

            output = _concatScratch.AsSpan(0, used);
            return true;
        }

        return false;
    }

    private bool TryDecompressSegment(ReadOnlySpan<byte> segment, Span<byte> destination, out int outputCount)
    {
        outputCount = 0;
        if (segment.Length < 1)
            return false;

        byte flags = segment[0];
        ReadOnlySpan<byte> payload = segment[1..];

        if ((flags & PacketCompressed) == 0)
        {
            if (payload.Length > destination.Length)
                return false;

            HistoryRingWrite(payload);
            payload.CopyTo(destination);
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
            ref readonly var tok = ref s_prefix[bitReader.PeekPrefix()];
            if (tok.PrefixLength == 0 || !bitReader.TryGetBits(tok.PrefixLength + tok.ValueBits, out uint code))
                return false;
            uint valBits = code & ((1u << tok.ValueBits) - 1);
            if (tok.TokenType == 0)
            {
                // Literal token
                if (outPos >= destination.Length)
                    return false;

                byte literal = (byte)(tok.ValueBase + valBits);
                _history[_historyIndex] = literal;
                if (_historyFilled < HistoryBufferSize)
                    _historyFilled++;
                if (++_historyIndex == HistoryBufferSize)
                    _historyIndex = 0;

                destination[outPos++] = literal;
            }
            else
            {
                uint distance = tok.ValueBase + valBits;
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

                    if (matchCount > (uint)(destination.Length - outPos))
                        return false;
                    if (distance > (uint)_historyFilled)
                        return false;

                    Span<byte> matchDest = destination.Slice(outPos, (int)matchCount);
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
                    if (rawCount > (uint)(destination.Length - outPos))
                        return false;
                    if (!bitReader.TryReadAlignedBytes((int)rawCount, out ReadOnlySpan<byte> rawSlice))
                        return false;

                    rawSlice.CopyTo(destination.Slice(outPos));
                    HistoryRingWrite(rawSlice);
                    outPos += (int)rawCount;
                }
            }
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
            CopyMatch(src, _history.AsSpan(_historyIndex, count));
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

    // History and output are disjoint. Cover short matches with two possibly overlapping stores.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void CopyMatch(ReadOnlySpan<byte> src, Span<byte> dst)
    {
        int n = src.Length;
        if (n >= 4 && n <= 8)
        {
            ref byte from = ref MemoryMarshal.GetReference(src);
            ref byte to = ref MemoryMarshal.GetReference(dst);
            Unsafe.WriteUnaligned(ref to, Unsafe.ReadUnaligned<uint>(ref from));
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref to, n - 4), Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref from, n - 4)));
        }
        else if (n == 3)
        {
            dst[0] = src[0];
            dst[1] = src[1];
            dst[2] = src[2];
        }
        else
        {
            src.CopyTo(dst);
        }
    }

    private void HistoryRingRead(int distance, Span<byte> dst)
    {
        int bytesLeft = dst.Length;
        int index = _historyIndex - distance;
        if (index < 0) index += HistoryBufferSize;
        int firstChunk = Math.Min(bytesLeft, distance);

        if (index + firstChunk <= HistoryBufferSize)
        {
            CopyMatch(_history.AsSpan(index, firstChunk), dst);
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
        private ulong _bits;
        private int _avail;

        public ZgfxBitReader(ReadOnlySpan<byte> data, int totalBits)
        {
            _data = data;
            _bitsRemaining = totalBits;
        }

        public readonly int BitsRemaining => _bitsRemaining;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void Fill()
        {
            if (_data.Length - _bytePos >= 4)
            {
                _bits |= (ulong)BinaryPrimitives.ReadUInt32BigEndian(_data[_bytePos..]) << (32 - _avail);
                _avail += 32;
                _bytePos += 4;
            }
            else
            {
                while (_bytePos < _data.Length)
                {
                    _bits |= (ulong)_data[_bytePos++] << (56 - _avail);
                    _avail += 8;
                }
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int PeekPrefix()
        {
            if (_avail < 9) Fill();
            // Short prefixes are replicated. Consumption still checks the logical tail.
            return (int)(_bits >> 55);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TryGetBits(int nbits, out uint value)
        {
            if (_bitsRemaining < nbits)
            {
                value = 0;
                return false;
            }
            if (_avail < nbits) Fill();
            value = (uint)(_bits >> (64 - nbits));
            _bits <<= nbits;
            _avail -= nbits;
            _bitsRemaining -= nbits;
            return true;
        }

        public void AlignToByte()
        {
            _bytePos -= _avail / 8;
            _bitsRemaining = Math.Max(0, _bitsRemaining - (_avail & 7));
            _avail = 0;
            _bits = 0;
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

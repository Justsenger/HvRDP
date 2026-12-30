using System.Runtime.CompilerServices;
using System.Buffers.Binary;

namespace HvRDP.Codecs;

/// <summary>
/// MSB-first 64-bit prefetch bitstream reader supporting zero-padded shifts past the end of the buffer.
/// </summary>
internal ref struct RfxBitStream
{
    private readonly ReadOnlySpan<byte> _buffer;
    private int _pointerOffset;
    private uint _position;
    private readonly uint _length;
    private ulong _bits;
    private int _avail;

    public RfxBitStream(ReadOnlySpan<byte> data)
    {
        _buffer = data;
        _length = (uint)data.Length * 8;
        Refill();
    }

    public readonly uint Accumulator => (uint)(_bits >> 32);
    public readonly uint Position => _position;
    public readonly uint Length => _length;
    public readonly uint RemainingBits => _position < _length ? _length - _position : 0;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Refill()
    {
        uint next = 0;
        if (_buffer.Length - _pointerOffset >= 4)
        {
            next = BinaryPrimitives.ReadUInt32BigEndian(_buffer[_pointerOffset..]);
            _pointerOffset += 4;
        }
        else
        {
            for (int shift = 24; _pointerOffset < _buffer.Length; shift -= 8)
                next |= (uint)_buffer[_pointerOffset++] << shift;
        }
        _bits |= (ulong)next << (32 - _avail);
        _avail += 32;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Shift(uint nbits)
    {
        if (nbits < 32) Advance(nbits);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Advance(uint count)
    {
        _bits <<= (int)count;
        _position += count;
        _avail -= (int)count;
        if (_avail < 32) Refill();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Shift32() => Advance(32);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public short ReadBitsInt16(uint numBits)
    {
        uint mask = (1u << (int)numBits) - 1u;
        short val = (short)((Accumulator >> (int)(32u - numBits)) & mask);
        Shift(numBits);
        return val;
    }
}

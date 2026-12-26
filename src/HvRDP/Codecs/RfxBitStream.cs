using System.Buffers;
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace HvRDP.Codecs;

internal enum RlgrMode : byte
{
    Rlgr1 = 1,
    Rlgr3 = 3,
}

/// <summary>
/// MSB-first 32-bit prefetch bitstream reader supporting zero-padded shifts past the end of the buffer.
/// </summary>
internal ref struct RfxBitStream
{
    private readonly ReadOnlySpan<byte> _buffer;
    private int _pointerOffset;
    private uint _position;
    private readonly uint _length;
    private readonly uint _capacity;
    private uint _offset;
    private uint _prefetch;
    private uint _accumulator;

    public RfxBitStream(ReadOnlySpan<byte> data)
    {
        _buffer = data;
        _pointerOffset = 0;
        _position = 0;
        _capacity = (uint)data.Length;
        _length = _capacity * 8u;
        _offset = 0;
        _prefetch = 0;
        _accumulator = 0;
        Fetch();
    }

    public readonly uint Accumulator => _accumulator;
    public readonly uint Position => _position;
    public readonly uint Length => _length;

    public readonly uint RemainingBits => _position < _length ? (_length - _position) : 0u;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Prefetch()
    {
        uint p = 0;
        int baseIdx = _pointerOffset + 4;
        if ((uint)baseIdx < _capacity)
            p |= (uint)_buffer[baseIdx] << 24;
        if ((uint)(baseIdx + 1) < _capacity)
            p |= (uint)_buffer[baseIdx + 1] << 16;
        if ((uint)(baseIdx + 2) < _capacity)
            p |= (uint)_buffer[baseIdx + 2] << 8;
        if ((uint)(baseIdx + 3) < _capacity)
            p |= _buffer[baseIdx + 3];
        _prefetch = p;
    }

    private void Fetch()
    {
        uint a = 0;
        if ((uint)_pointerOffset < _capacity)
            a |= (uint)_buffer[_pointerOffset] << 24;
        if ((uint)(_pointerOffset + 1) < _capacity)
            a |= (uint)_buffer[_pointerOffset + 1] << 16;
        if ((uint)(_pointerOffset + 2) < _capacity)
            a |= (uint)_buffer[_pointerOffset + 2] << 8;
        if ((uint)(_pointerOffset + 3) < _capacity)
            a |= _buffer[_pointerOffset + 3];
        _accumulator = a;
        Prefetch();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Shift(uint nbits)
    {
        if (nbits == 0 || nbits >= 32)
            return;

        _accumulator <<= (int)nbits;
        _position += nbits;
        _offset += nbits;

        uint mask = (1u << (int)nbits) - 1u;
        _accumulator |= (_prefetch >> (int)(32u - nbits)) & mask;
        _prefetch <<= (int)nbits;

        if (_offset >= 32u)
        {
            _offset -= 32u;
            _pointerOffset += 4;
            Prefetch();
            if (_offset != 0)
            {
                uint mask2 = (1u << (int)_offset) - 1u;
                _accumulator |= (_prefetch >> (int)(32u - _offset)) & mask2;
                _prefetch <<= (int)_offset;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Shift32()
    {
        Shift(16);
        Shift(16);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public short ReadBitsInt16(uint numBits)
    {
        uint mask = (1u << (int)numBits) - 1u;
        short val = (short)((_accumulator >> (int)(32u - numBits)) & mask);
        Shift(numBits);
        return val;
    }
}

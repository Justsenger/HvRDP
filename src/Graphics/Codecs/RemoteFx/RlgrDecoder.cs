using System.Numerics;

namespace HvRDP.Codecs;

/// <summary>
/// <c>RLGR1</c> and <c>RLGR3</c> run-length Golomb-Rice entropy decoder.
/// </summary>
internal static class RlgrDecoder
{
    private const uint KpMax = 80;
    private const int Lsgr = 3;
    private const uint UpGr = 4;
    private const uint DnGr = 6;
    private const uint UqGr = 3;
    private const uint DqGr = 3;

    public static bool TryDecode(RlgrMode mode, ReadOnlySpan<byte> src, Span<short> dst)
    {
        if (src.IsEmpty || dst.IsEmpty)
            return false;

        uint k = 1;
        uint kp = k << Lsgr;
        uint kr = 1;
        uint krp = kr << Lsgr;

        var bs = new RfxBitStream(src);
        int outPos = 0;
        int dstLen = dst.Length;

        while (bs.RemainingBits > 0 && outPos < dstLen)
        {
            if (k != 0)
            {
                // Run-Length (RL) Mode
                uint run = 0;
                uint cnt = (uint)BitOperations.LeadingZeroCount(bs.Accumulator);
                uint nbits = bs.RemainingBits;
                if (cnt > nbits)
                    cnt = nbits;

                uint vk = cnt;
                while (cnt == 32 && bs.RemainingBits > 0)
                {
                    bs.Shift32();
                    cnt = (uint)BitOperations.LeadingZeroCount(bs.Accumulator);
                    nbits = bs.RemainingBits;
                    if (cnt > nbits)
                        cnt = nbits;
                    vk += cnt;
                }

                if (bs.RemainingBits <= cnt)
                    break;
                if (cnt == 31) bs.Shift32();
                else bs.Shift(cnt + 1);

                while (vk > 0)
                {
                    vk--;
                    run += 1u << (int)k;
                    kp += UpGr;
                    if (kp > KpMax)
                        kp = KpMax;
                    k = kp >> Lsgr;
                }

                if (bs.RemainingBits < k)
                    break;

                if (k > 0)
                {
                    uint mask = (1u << (int)k) - 1u;
                    run += (bs.Accumulator >> (int)(32u - k)) & mask;
                    bs.Shift(k);
                }

                if (bs.RemainingBits < 1)
                    break;

                uint sign = (bs.Accumulator & 0x80000000u) != 0 ? 1u : 0u;
                bs.Shift(1);

                cnt = (uint)BitOperations.LeadingZeroCount(~bs.Accumulator);
                nbits = bs.RemainingBits;
                if (cnt > nbits)
                    cnt = nbits;

                vk = cnt;
                while (cnt == 32 && bs.RemainingBits > 0)
                {
                    bs.Shift32();
                    cnt = (uint)BitOperations.LeadingZeroCount(~bs.Accumulator);
                    nbits = bs.RemainingBits;
                    if (cnt > nbits)
                        cnt = nbits;
                    vk += cnt;
                }

                if (vk != 0) bs.Shift(cnt);
                if (bs.RemainingBits < 1)
                    return false;
                bs.Shift(1);

                if (bs.RemainingBits < kr)
                    return false;

                ushort code = 0;
                if (kr > 0)
                {
                    uint mask = (1u << (int)kr) - 1u;
                    code = (ushort)((bs.Accumulator >> (int)(32u - kr)) & mask);
                    bs.Shift(kr);
                }

                if (vk >= 65536u || (vk << (int)kr) > 0xFFFFu)
                    return false;
                code |= (ushort)(vk << (int)kr);

                if (vk == 0)
                {
                    krp = krp > 2 ? (krp - 2) : 0;
                    kr = krp >> Lsgr;
                }
                else if (vk != 1)
                {
                    krp += vk;
                    if (krp > KpMax)
                        krp = KpMax;
                    kr = krp >> Lsgr;
                }

                kp = kp > DnGr ? (kp - DnGr) : 0;
                k = kp >> Lsgr;

                int code1 = code + 1;
                if (code1 > short.MaxValue || code1 < short.MinValue)
                    return false;

                short mag = sign != 0 ? (short)(-code1) : (short)code1;

                int zeroCount = (int)Math.Min(run, (uint)(dstLen - outPos));
                if (zeroCount > 0)
                {
                    if (zeroCount <= 4)
                    {
                        dst[outPos] = 0;
                        if (zeroCount >= 2) dst[outPos + 1] = 0;
                        if (zeroCount >= 3) dst[outPos + 2] = 0;
                        if (zeroCount == 4) dst[outPos + 3] = 0;
                    }
                    else dst.Slice(outPos, zeroCount).Clear();
                    outPos += zeroCount;
                }

                if (outPos < dstLen)
                    dst[outPos++] = mag;
            }
            else
            {
                // Golomb-Rice (GR) Mode
                uint cnt = (uint)BitOperations.LeadingZeroCount(~bs.Accumulator);
                uint nbits = bs.RemainingBits;
                if (cnt > nbits)
                    cnt = nbits;

                uint vk = cnt;
                while (cnt == 32 && bs.RemainingBits > 0)
                {
                    bs.Shift32();
                    cnt = (uint)BitOperations.LeadingZeroCount(~bs.Accumulator);
                    nbits = bs.RemainingBits;
                    if (cnt > nbits)
                        cnt = nbits;
                    vk += cnt;
                }

                if (vk != 0) bs.Shift(cnt);
                if (bs.RemainingBits < 1)
                {
                    if (vk != 0) return false;
                    break;
                }
                bs.Shift(1);

                if (bs.RemainingBits < kr)
                {
                    if (vk != 0) return false;
                    if (bs.RemainingBits > 0 && (bs.Accumulator >> (int)(32u - bs.RemainingBits)) != 0)
                        return false;
                    break;
                }

                ushort code = 0;
                if (kr > 0)
                {
                    uint mask = (1u << (int)kr) - 1u;
                    code = (ushort)((bs.Accumulator >> (int)(32u - kr)) & mask);
                    bs.Shift(kr);
                }

                if (vk >= 65536u || (vk << (int)kr) > 0xFFFFu)
                    return false;
                code |= (ushort)(vk << (int)kr);

                if (vk == 0)
                {
                    krp = krp > 2 ? (krp - 2) : 0;
                    kr = krp >> Lsgr;
                }
                else if (vk != 1)
                {
                    krp += vk;
                    if (krp > KpMax)
                        krp = KpMax;
                    kr = krp >> Lsgr;
                }

                if (mode == RlgrMode.Rlgr1)
                {
                    short mag;
                    if (code == 0)
                    {
                        kp += UqGr;
                        if (kp > KpMax)
                            kp = KpMax;
                        k = kp >> Lsgr;
                        mag = 0;
                    }
                    else
                    {
                        kp = kp > DqGr ? (kp - DqGr) : 0;
                        k = kp >> Lsgr;

                        int codeShift = code >> 1;
                        int code1Shift = (code + 1) >> 1;
                        if (codeShift > short.MaxValue || code1Shift > short.MaxValue)
                            return false;

                        mag = (code & 1) != 0 ? (short)(-code1Shift) : (short)codeShift;
                    }

                    if (outPos < dstLen)
                        dst[outPos++] = mag;
                }
                else
                {
                    uint nIdx = 0;
                    if (code != 0)
                    {
                        if (code > short.MaxValue)
                            return false;
                        nIdx = 32u - (uint)BitOperations.LeadingZeroCount((uint)code);
                    }

                    if (bs.RemainingBits < nIdx)
                        return false;

                    uint val1 = 0;
                    if (nIdx > 0)
                    {
                        uint mask = (1u << (int)nIdx) - 1u;
                        val1 = (bs.Accumulator >> (int)(32u - nIdx)) & mask;
                        bs.Shift(nIdx);
                    }

                    uint val2 = code - val1;
                    if (val1 != 0 && val2 != 0)
                    {
                        kp = kp > (2 * DqGr) ? (kp - (2 * DqGr)) : 0;
                        k = kp >> Lsgr;
                    }
                    else if (val1 == 0 && val2 == 0)
                    {
                        kp += 2 * UqGr;
                        if (kp > KpMax)
                            kp = KpMax;
                        k = kp >> Lsgr;
                    }

                    uint val1Shift = val1 >> 1;
                    uint val11Shift = (val1 + 1u) >> 1;
                    if (val1Shift > (uint)short.MaxValue || val11Shift > (uint)short.MaxValue)
                        return false;

                    short mag1 = (val1 & 1u) != 0 ? (short)(-(int)val11Shift) : (short)val1Shift;
                    if (outPos < dstLen)
                        dst[outPos++] = mag1;

                    uint val2Shift = val2 / 2u;
                    uint val21Shift = (val2 + 1u) / 2u;
                    if (val2Shift > (uint)short.MaxValue || val21Shift > (uint)short.MaxValue)
                        return false;

                    short mag2 = (val2 & 1u) != 0 ? (short)(-(int)val21Shift) : (short)val2Shift;
                    if (outPos < dstLen)
                        dst[outPos++] = mag2;
                }
            }
        }

        if (outPos < dstLen)
            dst[outPos..].Clear();

        return true;
    }
}

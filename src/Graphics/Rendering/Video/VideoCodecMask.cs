namespace HvRDP.Graphics;

[Flags]
internal enum VideoCodecMask : byte
{
    None = 0,
    H264 = 1,
    Hevc = 2,
    All = H264 | Hevc
}

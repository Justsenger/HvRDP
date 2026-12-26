namespace HvRDP;

/// <summary>
/// PCM sample encoding used by redirected audio endpoints.
/// </summary>
public enum HvRdpAudioSampleFormat : byte
{
    /// <summary>16-bit signed little-endian integer PCM.</summary>
    Signed16LittleEndian = 0,
    /// <summary>32-bit IEEE 754 little-endian floating-point PCM.</summary>
    Float32LittleEndian = 1,
}

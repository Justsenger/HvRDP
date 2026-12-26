namespace HvRDP;

/// <summary>
/// Decoded PCM audio packet delivered from the virtual machine.
/// </summary>
/// <param name="Format">PCM stream format.</param>
/// <param name="PcmBytes">Interleaved PCM sample bytes.</param>
/// <param name="Sequence">Monotonic packet sequence number.</param>
/// <param name="Timestamp">Presentation timestamp relative to stream start.</param>
public sealed record HvRdpAudioPacket(
    HvRdpAudioFormat Format,
    byte[] PcmBytes,
    long Sequence,
    TimeSpan Timestamp);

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

/// <summary>
/// PCM stream format negotiated for audio output or microphone input.
/// </summary>
/// <param name="SampleRate">Samples per second in Hz (`8000..96000`).</param>
/// <param name="Channels">Channel count (`1` or `2`).</param>
/// <param name="SampleFormat">Sample encoding.</param>
public readonly record struct HvRdpAudioFormat(
    uint SampleRate,
    ushort Channels,
    HvRdpAudioSampleFormat SampleFormat)
{
    /// <summary>Size in bytes of a single channel sample.</summary>
    public int BytesPerSample => SampleFormat == HvRdpAudioSampleFormat.Float32LittleEndian ? 4 : 2;
    /// <summary>Size in bytes of one multi-channel audio frame.</summary>
    public int BlockAlign => Channels * BytesPerSample;

    /// <summary>Indicates whether the format falls within supported sample rate, channel, and encoding bounds.</summary>
    public bool IsValid =>
        SampleRate >= HvRdpLimits.MinAudioSampleRate &&
        SampleRate <= HvRdpLimits.MaxAudioSampleRate &&
        Channels is >= 1 and <= HvRdpLimits.MaxAudioChannels &&
        SampleFormat is HvRdpAudioSampleFormat.Signed16LittleEndian or HvRdpAudioSampleFormat.Float32LittleEndian;
}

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

/// <summary>
/// Audio playback endpoint receiving PCM audio from the virtual machine.
/// </summary>
public interface IHvRdpAudioOutputEndpoint
{
    /// <summary>Indicates whether the virtual machine audio playback channel is ready.</summary>
    bool IsAvailable { get; }
    /// <summary>Fires when playback channel availability changes.</summary>
    event Action<bool>? AvailabilityChanged;
    /// <summary>Fires when a decoded PCM packet arrives.</summary>
    event Action<HvRdpAudioPacket>? AudioReceived;
}

/// <summary>
/// Audio recording endpoint sending host microphone PCM audio into the virtual machine.
/// </summary>
public interface IHvRdpAudioInputEndpoint
{
    /// <summary>Indicates whether the virtual machine is actively capturing audio input.</summary>
    bool IsAvailable { get; }
    /// <summary>Currently active capture format requested by the virtual machine, or <see langword="null"/> when inactive.</summary>
    HvRdpAudioFormat? ActiveFormat { get; }
    /// <summary>Fires when capture state or negotiated format changes.</summary>
    event Action<bool>? AvailabilityChanged;
    /// <summary>Queues a block-aligned PCM buffer matching <see cref="ActiveFormat"/>.</summary>
    bool SendAudio(HvRdpAudioFormat format, ReadOnlySpan<byte> pcmBytes);
}

namespace HvRDP;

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

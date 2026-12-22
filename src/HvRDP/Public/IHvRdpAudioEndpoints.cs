namespace HvRDP;

public enum HvRdpAudioSampleFormat : byte
{
    Signed16LittleEndian = 0,
    Float32LittleEndian = 1,
}

public readonly record struct HvRdpAudioFormat(
    uint SampleRate,
    ushort Channels,
    HvRdpAudioSampleFormat SampleFormat)
{
    public int BytesPerSample => SampleFormat == HvRdpAudioSampleFormat.Float32LittleEndian ? 4 : 2;
    public int BlockAlign => Channels * BytesPerSample;

    public bool IsValid =>
        SampleRate >= HvRdpLimits.MinAudioSampleRate &&
        SampleRate <= HvRdpLimits.MaxAudioSampleRate &&
        Channels is >= 1 and <= HvRdpLimits.MaxAudioChannels &&
        SampleFormat is HvRdpAudioSampleFormat.Signed16LittleEndian or HvRdpAudioSampleFormat.Float32LittleEndian;
}

public sealed record HvRdpAudioPacket(
    HvRdpAudioFormat Format,
    byte[] PcmBytes,
    long Sequence,
    TimeSpan Timestamp);

public interface IHvRdpAudioOutputEndpoint
{
    bool IsAvailable { get; }
    event Action<bool>? AvailabilityChanged;
    event Action<HvRdpAudioPacket>? AudioReceived;
}

public interface IHvRdpAudioInputEndpoint
{
    bool IsAvailable { get; }
    HvRdpAudioFormat? ActiveFormat { get; }
    event Action<bool>? AvailabilityChanged;
    bool SendAudio(HvRdpAudioFormat format, ReadOnlySpan<byte> pcmBytes);
}

namespace HvRDP;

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

namespace HvRDP;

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

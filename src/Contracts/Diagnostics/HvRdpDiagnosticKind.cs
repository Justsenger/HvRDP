namespace HvRDP;

/// <summary>
/// Language-neutral event identifier for low-frequency session, protocol, channel, and graphics transitions.
/// </summary>
public enum HvRdpDiagnosticKind : ushort
{
    /// <summary>Loopback VMMS peer verified and outer TLS handshake completed.</summary>
    TransportConnected = 1,
    /// <summary>Inner X.224 security protocol and MCS/GCC conference parameters negotiated.</summary>
    SecurityNegotiated = 2,
    /// <summary>Session capability exchange and activation completed.</summary>
    SessionActivated = 3,
    /// <summary>Direct3D 11 device and DXGI video pipeline initialization completed or fell back to CPU.</summary>
    GraphicsDeviceInitialized = 4,
    /// <summary>Enhanced <c>rdpgfx</c> capability version and flags confirmed by the virtual machine.</summary>
    GfxCapabilitiesConfirmed = 5,
    /// <summary>A new graphics codec bit was observed for the first time in the current connection.</summary>
    GfxCodecObserved = 6,
    /// <summary>Hardware video decoder MFT initialization or frame transform failed.</summary>
    VideoDecoderFailed = 7,
    /// <summary>Direct3D 11 device removal or reset was detected and recovery was attempted.</summary>
    GraphicsDeviceLost = 8,
    /// <summary>Internal seamless session reconnection started for quality change or self-healing fallback.</summary>
    SessionReconnecting = 9,
    /// <summary>Dynamic display layout request was rejected by the virtual machine or channel state.</summary>
    DisplayResizeRejected = 10,
    /// <summary>Clipboard channel recovered from an unacknowledged format list or unanswered remote request timeout.</summary>
    ClipboardTimeoutRecovered = 11,
    /// <summary>Session terminated and emitted its final disconnect classification.</summary>
    SessionDisconnected = 12,
}

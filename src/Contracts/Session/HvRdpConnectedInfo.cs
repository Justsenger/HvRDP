namespace HvRDP;

/// <summary>
/// Negotiated session capabilities reported when connection activation completes.
/// </summary>
/// <param name="EnhancedMode">Indicates whether the session is running in enhanced mode.</param>
/// <param name="SupportsUnicodeInput">Indicates whether fast-path Unicode keyboard events are accepted.</param>
/// <param name="SupportsRelativePointer">Indicates whether relative pointer movement events are accepted.</param>
/// <param name="SelectedProtocol">Inner X.224 security protocol selected by the virtual machine.</param>
public readonly record struct HvRdpConnectedInfo(
    bool EnhancedMode,
    bool SupportsUnicodeInput,
    bool SupportsRelativePointer,
    uint SelectedProtocol);

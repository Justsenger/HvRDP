namespace HvRDP;

/// <summary>
/// Final termination details reported when a session disconnects.
/// </summary>
/// <param name="ErrorCode">High-level session error classification.</param>
/// <param name="NativeSubCode">Protocol or server-reported error subcode, or <c>0</c> when none was sent.</param>
/// <param name="Message">Optional diagnostic description.</param>
/// <param name="CancelledByCaller">Indicates whether disconnection was initiated locally by disposing the session.</param>
public readonly record struct HvRdpDisconnectInfo(
    HvRdpErrorCode ErrorCode,
    uint NativeSubCode,
    string? Message,
    bool CancelledByCaller);

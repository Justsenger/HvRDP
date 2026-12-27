namespace HvRDP;

/// <summary>
/// Severity classification for structured <see cref="HvRdpDiagnosticEvent"/> notifications.
/// </summary>
public enum HvRdpDiagnosticSeverity : byte
{
    /// <summary>Detailed step or trace transition.</summary>
    Verbose = 0,
    /// <summary>Normal session lifecycle or capability milestone.</summary>
    Information = 1,
    /// <summary>Recoverable protocol, channel, or graphics fallback.</summary>
    Warning = 2,
    /// <summary>Unrecoverable failure terminating an operation or session.</summary>
    Error = 3,
}

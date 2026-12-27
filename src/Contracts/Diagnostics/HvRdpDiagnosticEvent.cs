namespace HvRDP;

/// <summary>
/// Zero-allocation structured diagnostic record containing only numeric and enum session telemetry.
/// </summary>
/// <param name="Kind">Milestone, fallback, or failure event kind.</param>
/// <param name="Severity">Diagnostic severity level.</param>
/// <param name="State">Primary event-specific state, mode, version, or capability bitmask.</param>
/// <param name="Value">Secondary event-specific numeric value, packed dimensions, or adapter identifier.</param>
/// <param name="HResult">Associated native <c>HRESULT</c> or protocol subcode, or <c>0</c> when none applies.</param>
public readonly record struct HvRdpDiagnosticEvent(
    HvRdpDiagnosticKind Kind,
    HvRdpDiagnosticSeverity Severity,
    long State = 0,
    long Value = 0,
    int HResult = 0);

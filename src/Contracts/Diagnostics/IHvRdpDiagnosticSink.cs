namespace HvRDP;

/// <summary>
/// Optional observer receiving low-frequency, privacy-safe structured diagnostic events from a session.
/// </summary>
public interface IHvRdpDiagnosticSink
{
    /// <summary>
    /// Called synchronously when a session milestone, fallback, or error occurs.
    /// Implementations must be thread-safe and non-blocking.
    /// </summary>
    void OnDiagnostic(in HvRdpDiagnosticEvent diagnostic);

    internal static void Report(
        IHvRdpDiagnosticSink? sink,
        HvRdpDiagnosticKind kind,
        HvRdpDiagnosticSeverity severity,
        long state = 0,
        long value = 0,
        int hresult = 0)
    {
        if (sink is null)
            return;

        var item = new HvRdpDiagnosticEvent(kind, severity, state, value, hresult);
        try
        {
            sink.OnDiagnostic(in item);
        }
        catch
        {
            // Observer faults must never perturb transport, channel, or graphics execution.
        }
    }
}

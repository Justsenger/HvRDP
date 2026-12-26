namespace HvRDP;

/// <summary>
/// Describes how a committed <see cref="HvRdpFrame"/> differs from its predecessor.
/// </summary>
public enum HvRdpFrameUpdateKind : byte
{
    /// <summary>Desktop pixels did not change (for example, cursor-only update).</summary>
    Unchanged = 0,
    /// <summary>Incremental update relative to <see cref="HvRdpFrame.BaseSequence"/>.</summary>
    Delta = 1,
    /// <summary>Full desktop refresh.</summary>
    Full = 2,
}

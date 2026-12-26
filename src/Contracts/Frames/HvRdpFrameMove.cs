namespace HvRDP;

/// <summary>
/// Intra-frame surface copy operation recorded for an incremental frame update.
/// </summary>
/// <param name="SourceX">Source top-left X coordinate.</param>
/// <param name="SourceY">Source top-left Y coordinate.</param>
/// <param name="Destination">Destination rectangle.</param>
public readonly record struct HvRdpFrameMove(int SourceX, int SourceY, HvRdpRect Destination);

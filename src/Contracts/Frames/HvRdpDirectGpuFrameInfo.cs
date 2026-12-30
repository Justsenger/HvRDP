namespace HvRDP;

/// <summary>Metadata for the latest complete desktop on the session's Direct3D 11 device.</summary>
/// <param name="AdapterLuid">Local identifier of the graphics adapter.</param>
/// <param name="DeviceGeneration">Changes whenever the session replaces its device, even on the same adapter.</param>
/// <param name="Epoch">Output generation, including changes to delivery mode and dimensions.</param>
/// <param name="Sequence">Monotonically increasing publication sequence within the session.</param>
/// <param name="Width">Required destination width in pixels.</param>
/// <param name="Height">Required destination height in pixels.</param>
/// <param name="IsRefinement">True if all pending updates for this reader only refine existing content.</param>
public readonly record struct HvRdpDirectGpuFrameInfo(
    long AdapterLuid, long DeviceGeneration, ulong Epoch, long Sequence, int Width, int Height, bool IsRefinement);

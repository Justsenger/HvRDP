namespace HvRDP;

/// <summary>
/// Consumer interface for pulling shared Direct3D 11 GPU textures or switching back to CPU frame readback.
/// </summary>
public interface IHvRdpGpuFrameReader
{
    /// <summary>Acquires the most recent GPU frame, or <see langword="null"/> if no newer GPU frame is ready.</summary>
    HvRdpGpuFrame? TakeLatest();
    /// <summary>Requests CPU frame readback and returns the new GPU texture pool epoch, or zero for an inactive reader.</summary>
    ulong RequestCpu();
}

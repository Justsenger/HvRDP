namespace HvRDP;

/// <summary>Pulls completed GPU frames directly into a texture on the session's device.</summary>
/// <remarks>Dispose this reader or its subscription to unsubscribe. Device leases have independent lifetimes.</remarks>
public interface IHvRdpDirectGpuFrameReader : IDisposable
{
    /// <summary>Acquires a device lease, or returns null when hardware rendering or the reader is unavailable.</summary>
    HvRdpDirectGpuDeviceLease? AcquireDevice();

    /// <summary>Inspects the latest unconsumed frame without copying or reserving it.</summary>
    bool TryPeekLatest(out HvRdpDirectGpuFrameInfo info);

    /// <summary>Queues a single copy to a live ID3D11Texture2D on the leased device and consumes this reader's latest frame.</summary>
    /// <remarks>
    /// Supply an unmapped, writable, single-sample BGRA8 UNORM texture with one mip and one array slice.
    /// Keep the texture alive for the call. Prepare the swap chain and wait for presentation before this call,
    /// then present after it returns. A newer frame can supersede a peek. On failure, peek again and check the
    /// device generation and dimensions. A rejected destination does not consume the frame.
    /// </remarks>
    bool TryCopyLatestTo(nint destinationTexture, long expectedDeviceGeneration, out HvRdpDirectGpuFrameInfo info);

    /// <summary>Requests CPU delivery for the session and returns the new epoch, or zero for an inactive reader.</summary>
    ulong RequestCpu();
}

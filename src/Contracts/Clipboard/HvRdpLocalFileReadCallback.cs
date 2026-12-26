namespace HvRDP;

/// <summary>
/// Callback invoked on demand when the virtual machine requests the size or a byte range of an announced host file.
/// </summary>
public delegate Task<byte[]?> HvRdpLocalFileReadCallback(
    int fileIndex,
    bool querySizeOnly,
    long offset,
    int requestedCount,
    CancellationToken cancellationToken);

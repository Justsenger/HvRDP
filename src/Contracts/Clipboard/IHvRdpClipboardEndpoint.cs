namespace HvRDP;

/// <summary>
/// Bidirectional clipboard endpoint supporting text, rich text, HTML, images, and 64-bit streaming files.
/// </summary>
public interface IHvRdpClipboardEndpoint
{
    /// <summary>Indicates whether the clipboard channel has completed initialization.</summary>
    bool IsAvailable { get; }
    /// <summary>Indicates whether both peers negotiated streaming file clipboard capabilities.</summary>
    bool SupportsStreamingFiles { get; }
    /// <summary>Controls whether incoming remote file descriptor lists are fetched and reported via <see cref="FilesReceived"/>.</summary>
    bool EnableRemoteFileLists { get; set; }

    /// <summary>Fires when clipboard channel readiness changes.</summary>
    event Action<bool>? AvailabilityChanged;
    /// <summary>Fires when a remote clipboard ownership change invalidates a previous file epoch.</summary>
    event Action<uint>? RemoteClipboardReset;
    /// <summary>Fires when a non-file clipboard snapshot is received from the virtual machine.</summary>
    event Action<HvRdpClipboardSnapshot>? ClipboardReceived;
    /// <summary>Fires when a remote file list is received from the virtual machine.</summary>
    event Action<HvRdpRemoteFileList>? FilesReceived;

    /// <summary>Publishes a non-file clipboard snapshot to the virtual machine.</summary>
    bool SetClipboard(HvRdpClipboardSnapshot snapshot);
    /// <summary>Publishes a streaming host file list to the virtual machine and waits for format acknowledgement.</summary>
    Task<bool> AnnounceFilesAsync(
        IReadOnlyList<HvRdpFileDescriptor> files,
        HvRdpLocalFileReadCallback readCallback,
        CancellationToken cancellationToken = default);
    /// <summary>Withdraws any currently announced host file list.</summary>
    void RevokeFiles();
    /// <summary>Injects a synthetic paste shortcut when a host file announcement is active.</summary>
    bool PasteCurrentFiles();
    /// <summary>Queries the 64-bit byte length of a remote clipboard file in the specified <paramref name="epoch"/>.</summary>
    Task<long> ReadRemoteFileSizeAsync(uint epoch, int fileIndex, CancellationToken cancellationToken = default);
    /// <summary>Reads a byte range from a remote clipboard file in the specified <paramref name="epoch"/>.</summary>
    Task<byte[]> ReadRemoteFileRangeAsync(uint epoch, int fileIndex, long offset, int count, CancellationToken cancellationToken = default);
}

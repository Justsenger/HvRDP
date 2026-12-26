namespace HvRDP;

/// <summary>
/// Clipboard data formats supported by <see cref="IHvRdpClipboardEndpoint"/>.
/// </summary>
public enum HvRdpClipboardFormatKind : byte
{
    /// <summary>UTF-16 text (<c>CF_UNICODETEXT</c>).</summary>
    UnicodeText = 1,
    /// <summary>Device-independent bitmap (<c>CF_DIB</c>).</summary>
    Dib = 2,
    /// <summary>UTF-8 HTML clipboard fragment (<c>HTML Format</c>).</summary>
    HtmlFormat = 4,
    /// <summary>Extended bitmap header with alpha/color space (<c>CF_DIBV5</c>).</summary>
    DibV5 = 8,
    /// <summary>PNG image payload (<c>PNG</c>).</summary>
    Png = 16,
    /// <summary>Rich Text Format payload (<c>Rich Text Format</c>).</summary>
    Rtf = 32,
}

/// <summary>
/// Multi-format clipboard payload exchanged between host and virtual machine.
/// </summary>
/// <param name="Text">Plain Unicode text.</param>
/// <param name="DibBytes"><c>CF_DIB</c> payload without a 14-byte <c>BITMAPFILEHEADER</c>.</param>
/// <param name="HtmlBytes"><c>HTML Format</c> UTF-8 payload.</param>
/// <param name="DibV5Bytes"><c>CF_DIBV5</c> payload.</param>
/// <param name="PngBytes">Raw PNG image bytes.</param>
/// <param name="RtfBytes">Rich Text Format ASCII/UTF-8 bytes.</param>
public sealed record HvRdpClipboardSnapshot(
    string? Text = null,
    ReadOnlyMemory<byte>? DibBytes = null,
    ReadOnlyMemory<byte>? HtmlBytes = null,
    ReadOnlyMemory<byte>? DibV5Bytes = null,
    ReadOnlyMemory<byte>? PngBytes = null,
    ReadOnlyMemory<byte>? RtfBytes = null)
{
    /// <summary>Indicates whether all clipboard format slots are empty.</summary>
    public bool IsEmpty => Text is null && DibBytes is null && HtmlBytes is null &&
        DibV5Bytes is null && PngBytes is null && RtfBytes is null;
}

/// <summary>
/// Sanitized relative file or directory entry in a clipboard file list.
/// </summary>
/// <param name="RelativePath">Normalized relative path using backslash separators.</param>
/// <param name="IsDirectory">Indicates whether the entry is a directory.</param>
/// <param name="FileSize">64-bit file size in bytes when known.</param>
/// <param name="LastWriteTimeUtc">Last modification timestamp in UTC when available.</param>
/// <param name="FileAttributes">Win32 file attribute flags.</param>
public sealed record HvRdpFileDescriptor(
    string RelativePath,
    bool IsDirectory,
    long? FileSize,
    DateTimeOffset? LastWriteTimeUtc,
    uint FileAttributes);

/// <summary>
/// Generation-tagged list of remote files advertised by the virtual machine clipboard.
/// </summary>
/// <param name="Epoch">Clipboard generation token required when reading file sizes or ranges.</param>
/// <param name="Entries">Validated file and directory descriptors.</param>
public readonly record struct HvRdpRemoteFileList(
    uint Epoch,
    IReadOnlyList<HvRdpFileDescriptor> Entries);

/// <summary>
/// Callback invoked on demand when the virtual machine requests the size or a byte range of an announced host file.
/// </summary>
public delegate Task<byte[]?> HvRdpLocalFileReadCallback(
    int fileIndex,
    bool querySizeOnly,
    long offset,
    int requestedCount,
    CancellationToken cancellationToken);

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

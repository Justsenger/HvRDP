namespace HvRDP;

public enum HvRdpClipboardFormatKind : byte
{
    UnicodeText = 1,
    Dib = 2,
    HtmlFormat = 4,
    DibV5 = 8,
    Png = 16,
    Rtf = 32,
}

public sealed record HvRdpClipboardSnapshot(
    string? Text = null,
    ReadOnlyMemory<byte>? DibBytes = null,
    ReadOnlyMemory<byte>? HtmlBytes = null,
    ReadOnlyMemory<byte>? DibV5Bytes = null,
    ReadOnlyMemory<byte>? PngBytes = null,
    ReadOnlyMemory<byte>? RtfBytes = null)
{
    public bool IsEmpty => Text is null && DibBytes is null && HtmlBytes is null &&
        DibV5Bytes is null && PngBytes is null && RtfBytes is null;
}

public sealed record HvRdpFileDescriptor(
    string RelativePath,
    bool IsDirectory,
    long? FileSize,
    DateTimeOffset? LastWriteTimeUtc,
    uint FileAttributes);

public readonly record struct HvRdpRemoteFileList(
    uint Epoch,
    IReadOnlyList<HvRdpFileDescriptor> Entries);

public delegate Task<byte[]?> HvRdpLocalFileReadCallback(
    int fileIndex,
    bool querySizeOnly,
    long offset,
    int requestedCount,
    CancellationToken cancellationToken);

public interface IHvRdpClipboardEndpoint
{
    bool IsAvailable { get; }
    bool SupportsStreamingFiles { get; }
    bool EnableRemoteFileLists { get; set; }

    event Action<bool>? AvailabilityChanged;
    event Action<uint>? RemoteClipboardReset;
    event Action<HvRdpClipboardSnapshot>? ClipboardReceived;
    event Action<HvRdpRemoteFileList>? FilesReceived;

    bool SetClipboard(HvRdpClipboardSnapshot snapshot);
    Task<bool> AnnounceFilesAsync(
        IReadOnlyList<HvRdpFileDescriptor> files,
        HvRdpLocalFileReadCallback readCallback,
        CancellationToken cancellationToken = default);
    void RevokeFiles();
    bool PasteCurrentFiles();
    Task<long> ReadRemoteFileSizeAsync(uint epoch, int fileIndex, CancellationToken cancellationToken = default);
    Task<byte[]> ReadRemoteFileRangeAsync(uint epoch, int fileIndex, long offset, int count, CancellationToken cancellationToken = default);
}

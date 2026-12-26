namespace HvRDP;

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

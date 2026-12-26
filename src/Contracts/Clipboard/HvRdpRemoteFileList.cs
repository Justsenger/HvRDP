namespace HvRDP;

/// <summary>
/// Generation-tagged list of remote files advertised by the virtual machine clipboard.
/// </summary>
/// <param name="Epoch">Clipboard generation token required when reading file sizes or ranges.</param>
/// <param name="Entries">Validated file and directory descriptors.</param>
public readonly record struct HvRdpRemoteFileList(
    uint Epoch,
    IReadOnlyList<HvRdpFileDescriptor> Entries);

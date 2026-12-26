using System.Buffers.Binary;
using System.Text;

namespace HvRDP.Channels;

internal sealed partial class CliprdrChannel
{
    public async Task<bool> AnnounceFilesAsync(
        IReadOnlyList<HvRdpFileDescriptor> files,
        HvRdpLocalFileReadCallback readCallback,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(readCallback);
        cancellationToken.ThrowIfCancellationRequested();

        if (files.Count == 0 || files.Count > HvRdpLimits.MaxFileDescriptorEntries)
            throw new ArgumentOutOfRangeException(nameof(files), $"File count must be in [1..{HvRdpLimits.MaxFileDescriptorEntries}].");

        var normalized = new HvRdpFileDescriptor[files.Count];
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < files.Count; i++)
        {
            HvRdpFileDescriptor entry = files[i] ?? throw new ArgumentException("File descriptor entry cannot be null.", nameof(files));
            if (!TryNormalizeSafeRelativePath(entry.RelativePath, entry.IsDirectory, out string cleanRelPath))
                throw new ArgumentException($"Unsafe or invalid relative clipboard path '{entry.RelativePath}'.", nameof(files));
            if (!seenPaths.Add(cleanRelPath))
                throw new ArgumentException($"Duplicate normalized relative clipboard path '{cleanRelPath}'.", nameof(files));
            if (entry.FileSize is < 0)
                throw new ArgumentOutOfRangeException(nameof(files), "FileSize cannot be negative.");

            normalized[i] = entry with { RelativePath = cleanRelPath };
        }

        byte[] fgdBytes = SerializeFileGroupDescriptorW(normalized);
        var ackTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<bool>? previousAck = null;
        byte[]? pduToSend = null;
        byte[]? unlockPdu = null;
        ushort chId = 0;

        StaticChannelMux binding;
        lock (_gate)
        {
            binding = _staticMux;
            if (!IsAvailableLocked || !_streamFileClipEnabled || _expiredListReplies != 0)
                return false;

            _localSelectionRevision++;
            _localFilesRevision = _localSelectionRevision;
            _localData.Clear();

            _localFilesActive = true;
            _localFilesAcked = false;
            _localFgdBytes = fgdBytes;
            _localFiles = normalized;
            _localFileCallback = readCallback;

            previousAck = _pendingFileAnnounceAck;
            _pendingFileAnnounceAck = ackTcs;

            _remoteAdvGeneration++;
            _queuedRemoteRequests.Clear();
            ResetStagedSnapshotLocked();
            _remoteFiles = null;
            unlockPdu = RetireActiveRemoteLockLocked();

            ulong now = (ulong)Environment.TickCount64;
            chId = _channelId;
            if (_waitingListAck || _pendingRemoteStreams.Count > 0)
            {
                _announceAgain = true;
                _queuedFileDeadline = now + RemoteRequestTimeoutMs + ListAckTimeoutMs;
            }
            else
            {
                pduToSend = BuildCurrentLocalFormatListPduLocked(out int numFormats);
                if (numFormats > 0) MarkListSentLocked(now);
            }
        }

        previousAck?.TrySetResult(false);

        if (chId != 0)
        {
            if (unlockPdu is not null)
                binding.SendChannelPdu(chId, unlockPdu);
            if (pduToSend is not null)
                binding.SendChannelPdu(chId, pduToSend);
        }

        _signalDispatcher();

        using var reg = cancellationToken.Register(() =>
        {
            lock (_gate)
            {
                if (_pendingFileAnnounceAck != ackTcs) return;
                AbandonPendingFilesLocked();
            }
            ackTcs.TrySetCanceled(cancellationToken);
        });
        return await ackTcs.Task.ConfigureAwait(false);
    }

    public void RevokeFiles()
    {
        byte[]? emptyListPdu = null;
        ushort chId = 0;
        TaskCompletionSource<bool>? prevAck = null;

        StaticChannelMux binding;
        lock (_gate)
        {
            binding = _staticMux;
            if (!_localFilesActive)
                return;

            _localSelectionRevision++;
            _localFilesActive = false;
            _localFilesAcked = false;
            _localFgdBytes = null;
            _localFiles = null;
            _localFileCallback = null;
            _advertisedFiles = null;
            prevAck = _pendingFileAnnounceAck;
            _pendingFileAnnounceAck = null;

            if (IsAvailableLocked && !_waitingListAck && _pendingRemoteStreams.Count == 0)
            {
                emptyListPdu = BuildPacket(CbFormatList, 0, ReadOnlySpan<byte>.Empty);
                chId = _channelId;
            }
            else if (IsAvailableLocked)
            {
                _announceAgain = true;
            }
        }

        prevAck?.TrySetResult(false);
        if (emptyListPdu is not null && chId != 0)
            binding.SendChannelPdu(chId, emptyListPdu);
    }

    public bool PasteCurrentFiles()
    {
        lock (_gate)
        {
            if (!IsAvailableLocked || !_localFilesActive || !_localFilesAcked || _waitingListAck || _announceAgain)
                return false;
        }

        return _injectPasteCtrlV();
    }

    public async Task<long> ReadRemoteFileSizeAsync(uint epoch, int fileIndex, CancellationToken cancellationToken = default)
    {
        byte[] data = await IssueRemoteFileContentsRequestAsync(
            epoch,
            fileIndex,
            FileContentsSize,
            offset: 0,
            requestedCount: 8,
            cancellationToken).ConfigureAwait(false);

        if (data.Length != 8)
            throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, $"Remote FILECONTENTS_SIZE returned {data.Length} bytes instead of 8.");

        ulong rawSize = BinaryPrimitives.ReadUInt64LittleEndian(data);
        if (rawSize > long.MaxValue)
            throw new HvRdpProtocolException(HvRdpErrorCode.QuotaExceeded, "Remote file size exceeds Int64.MaxValue.");

        return (long)rawSize;
    }

    public Task<byte[]> ReadRemoteFileRangeAsync(uint epoch, int fileIndex, long offset, int count, CancellationToken cancellationToken = default)
    {
        if (offset < 0)
            throw new ArgumentOutOfRangeException(nameof(offset), "Offset must be non-negative.");
        if (count < 0 || count > HvRdpLimits.MaxFileChunkBytes || count > long.MaxValue - offset)
            throw new ArgumentOutOfRangeException(nameof(count), $"Requested chunk count must be in [0..{HvRdpLimits.MaxFileChunkBytes}] and within Int64 range.");

        return IssueRemoteFileContentsRequestAsync(
            epoch,
            fileIndex,
            FileContentsRange,
            offset,
            count,
            cancellationToken);
    }

    public static bool TryNormalizeSafeRelativePath(string? rawPath, bool isDirectory, out string normalizedRelativePath)
    {
        normalizedRelativePath = string.Empty;
        if (string.IsNullOrWhiteSpace(rawPath))
            return false;

        string candidate = rawPath.Replace('/', '\\');
        if (isDirectory && candidate.Length > 1 && candidate.EndsWith('\\'))
            candidate = candidate[..^1];

        if (candidate.Length == 0 || candidate.Length >= 260)
            return false;

        // Reject rooted paths, UNC paths, drive letters, and NTFS Alternate Data Streams (':').
        if (candidate[0] == '\\' || candidate.EndsWith('\\') || candidate.Contains(':'))
            return false;

        string[] segments = candidate.Split('\\');
        for (int i = 0; i < segments.Length; i++)
        {
            string seg = segments[i];
            if (seg.Length == 0 || seg is "." or "..")
                return false;

            if (seg[^1] is ' ' or '.')
                return false;

            for (int c = 0; c < seg.Length; c++)
            {
                char ch = seg[c];
                if (ch < 0x20 || ch is '<' or '>' or '"' or '|' or '?' or '*' or ':' or '/' or '\\')
                    return false;
            }

            int dot = seg.IndexOf('.');
            ReadOnlySpan<char> stem = (dot >= 0 ? seg.AsSpan(0, dot) : seg.AsSpan()).TrimEnd(' ');
            if (IsReservedWin32DeviceName(stem))
                return false;
        }

        normalizedRelativePath = string.Join('\\', segments);
        return normalizedRelativePath.Length is > 0 and < 260;
    }

    private static bool IsReservedWin32DeviceName(ReadOnlySpan<char> stem)
    {
        if (stem.Equals("CON", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("PRN", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("AUX", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("NUL", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("CONIN$", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("CONOUT$", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (stem.Length == 4 &&
            (stem.StartsWith("COM", StringComparison.OrdinalIgnoreCase) ||
             stem.StartsWith("LPT", StringComparison.OrdinalIgnoreCase)))
        {
            char d = stem[3];
            if ((d >= '1' && d <= '9') || d is '\u00B9' or '\u00B2' or '\u00B3')
                return true;
        }

        return false;
    }

    public static byte[] SerializeFileGroupDescriptorW(IReadOnlyList<HvRdpFileDescriptor> entries)
    {
        byte[] buf = new byte[4 + entries.Count * HvRdpLimits.FileDescriptorEntryBytes];
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0, 4), (uint)entries.Count);

        for (int i = 0; i < entries.Count; i++)
        {
            HvRdpFileDescriptor e = entries[i];
            Span<byte> slot = buf.AsSpan(4 + i * HvRdpLimits.FileDescriptorEntryBytes, HvRdpLimits.FileDescriptorEntryBytes);
            uint flags = FdAttributes | FdShowProgressUi;

            uint attrs = e.FileAttributes != 0
                ? e.FileAttributes
                : (e.IsDirectory ? FileAttributeDirectory : FileAttributeNormal);

            if (e.IsDirectory)
                attrs |= FileAttributeDirectory;
            else
                attrs &= ~FileAttributeDirectory;

            if (e.LastWriteTimeUtc is { } lwt)
            {
                try
                {
                    long ft = lwt.ToFileTime();
                    if (ft > 0)
                    {
                        flags |= FdWriteTime;
                        BinaryPrimitives.WriteUInt64LittleEndian(slot[56..64], (ulong)ft);
                    }
                }
                catch
                {
                }
            }

            if (!e.IsDirectory && e.FileSize is { } sz && sz >= 0)
            {
                flags |= FdFileSize;
                ulong usz = (ulong)sz;
                BinaryPrimitives.WriteUInt32LittleEndian(slot[64..68], (uint)(usz >> 32));
                BinaryPrimitives.WriteUInt32LittleEndian(slot[68..72], (uint)(usz & 0xFFFFFFFFUL));
            }

            BinaryPrimitives.WriteUInt32LittleEndian(slot[0..4], flags);
            BinaryPrimitives.WriteUInt32LittleEndian(slot[36..40], attrs);

            int maxChars = Math.Min(259, e.RelativePath.Length);
            _ = Encoding.Unicode.GetBytes(e.RelativePath.AsSpan(0, maxChars), slot.Slice(72, 520));
        }

        return buf;
    }

    private static bool TryParseRemoteFileGroupDescriptorW(ReadOnlySpan<byte> body, out List<HvRdpFileDescriptor> entries)
    {
        entries = [];
        if (body.Length < 4)
            return false;

        uint cItems = BinaryPrimitives.ReadUInt32LittleEndian(body[0..4]);
        if (cItems == 0 || cItems > HvRdpLimits.MaxFileDescriptorEntries)
            return false;

        long expectedLen = 4L + (long)cItems * HvRdpLimits.FileDescriptorEntryBytes;
        if (body.Length < expectedLen)
            return false;

        entries = new List<HvRdpFileDescriptor>((int)cItems);
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (uint i = 0; i < cItems; i++)
        {
            ReadOnlySpan<byte> slot = body.Slice(4 + (int)i * HvRdpLimits.FileDescriptorEntryBytes, HvRdpLimits.FileDescriptorEntryBytes);
            uint flags = BinaryPrimitives.ReadUInt32LittleEndian(slot[0..4]);
            uint attrs = BinaryPrimitives.ReadUInt32LittleEndian(slot[36..40]);
            bool isDir = (flags & FdAttributes) != 0 && (attrs & FileAttributeDirectory) != 0;

            string rawName = DecodeNullTerminatedUtf16(slot.Slice(72, 520));
            if (!TryNormalizeSafeRelativePath(rawName, isDir, out string safePath))
                return false;
            if (!seenPaths.Add(safePath))
            {
                if (!TryDisambiguateSafePath(safePath, isDir, seenPaths, out safePath))
                    return false;
            }

            long? size = null;
            if (!isDir && (flags & FdFileSize) != 0)
            {
                uint sizeHigh = BinaryPrimitives.ReadUInt32LittleEndian(slot[64..68]);
                uint sizeLow = BinaryPrimitives.ReadUInt32LittleEndian(slot[68..72]);
                ulong rawSize = ((ulong)sizeHigh << 32) | sizeLow;
                if (rawSize > long.MaxValue)
                    return false;
                size = (long)rawSize;
            }

            DateTimeOffset? lastWrite = null;
            if ((flags & FdWriteTime) != 0)
            {
                ulong ft = BinaryPrimitives.ReadUInt64LittleEndian(slot[56..64]);
                if (ft is > 0 and <= long.MaxValue)
                {
                    try { lastWrite = DateTimeOffset.FromFileTime((long)ft); }
                    catch { }
                }
            }

            entries.Add(new HvRdpFileDescriptor(safePath, isDir, size, lastWrite, attrs));
        }

        return true;
    }

    private static bool TryDisambiguateSafePath(string safePath, bool isDir, HashSet<string> seenPaths, out string uniquePath)
    {
        int sep = safePath.LastIndexOf('\\');
        string dir = sep >= 0 ? safePath[..(sep + 1)] : string.Empty;
        string leaf = sep >= 0 ? safePath[(sep + 1)..] : safePath;
        int dot = isDir ? -1 : leaf.LastIndexOf('.');
        string stem = dot > 0 ? leaf[..dot] : leaf;
        string ext = dot > 0 ? leaf[dot..] : string.Empty;
        for (int n = 2; n <= HvRdpLimits.MaxFileDescriptorEntries + 1; n++)
        {
            string candidate = $"{dir}{stem} ({n}){ext}";
            if (candidate.Length >= 260)
                break;
            if (seenPaths.Add(candidate))
            {
                uniquePath = candidate;
                return true;
            }
        }
        uniquePath = string.Empty;
        return false;
    }
}

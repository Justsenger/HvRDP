using System.Buffers.Binary;
using System.Text;
using HvRDP.Protocol;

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
        for (int i = 0; i < files.Count; i++)
        {
            HvRdpFileDescriptor entry = files[i] ?? throw new ArgumentException("File descriptor entry cannot be null.", nameof(files));
            if (!TryNormalizeSafeRelativePath(entry.RelativePath, entry.IsDirectory, out string cleanRelPath))
                throw new ArgumentException($"Unsafe or invalid relative clipboard path '{entry.RelativePath}'.", nameof(files));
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

        lock (_gate)
        {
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
                _staticMux.SendChannelPdu(chId, unlockPdu);
            if (pduToSend is not null)
                _staticMux.SendChannelPdu(chId, pduToSend);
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

        lock (_gate)
        {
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
            _staticMux.SendChannelPdu(chId, emptyListPdu);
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
        if (count < 0 || count > HvRdpLimits.MaxFileChunkBytes)
            throw new ArgumentOutOfRangeException(nameof(count), $"Requested chunk count must be in [0..{HvRdpLimits.MaxFileChunkBytes}].");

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
            stem.Equals("NUL", StringComparison.OrdinalIgnoreCase))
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

    private void HandleServerFileContentsRequest(ReadOnlySpan<byte> body)
    {
        if (body.Length < 24)
            throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Truncated CB_FILECONTENTS_REQUEST.");

        uint streamId = BinaryPrimitives.ReadUInt32LittleEndian(body[0..4]);
        uint listIndex = BinaryPrimitives.ReadUInt32LittleEndian(body[4..8]);
        uint dwFlags = BinaryPrimitives.ReadUInt32LittleEndian(body[8..12]);
        uint posLow = BinaryPrimitives.ReadUInt32LittleEndian(body[12..16]);
        uint posHigh = BinaryPrimitives.ReadUInt32LittleEndian(body[16..20]);
        uint cbRequested = BinaryPrimitives.ReadUInt32LittleEndian(body[20..24]);

        ulong pos = ((ulong)posHigh << 32) | posLow;
        bool isSize = (dwFlags & FileContentsSize) != 0;
        bool isRange = (dwFlags & FileContentsRange) != 0;

        ushort chId;
        HvRdpLocalFileReadCallback? callback = null;
        ulong capturedRevision;
        long generation;
        uint? lockId = body.Length == 28 ? BinaryPrimitives.ReadUInt32LittleEndian(body[24..]) : null;
        FileSelection? selection = null;

        lock (_gate)
        {
            chId = _channelId;
            generation = _connectionGeneration;
            if (lockId is uint id) _lockedFiles.TryGetValue(id, out selection);
            var files = lockId.HasValue ? selection?.Files : _localFiles;
            callback = lockId.HasValue ? selection?.Read : _localFileCallback;
            bool validFlags = body.Length is 24 or 28 && dwFlags is FileContentsSize or FileContentsRange &&
                (isSize ^ isRange) &&
                              (!isSize || (cbRequested == 8 && pos == 0)) &&
                              (!isRange || (cbRequested <= HvRdpLimits.MaxFileChunkBytes && pos <= long.MaxValue));

            if (!IsAvailableLocked ||
                !_streamFileClipEnabled ||
                files is null || callback is null || !validFlags ||
                listIndex >= (uint)files.Count || files[(int)listIndex].IsDirectory ||
                _activeLocalFileReads >= HvRdpLimits.MaxConcurrentFileStreams)
            {
                if (chId != 0)
                    _staticMux.SendChannelPdu(chId, BuildFileContentsResponsePdu(streamId, CbResponseFail, ReadOnlySpan<byte>.Empty));
                return;
            }

            _activeLocalFileReads++;
            capturedRevision = _localFilesRevision;
        }

        _ = ServeLocalFileContentsAsync(
            streamId,
            (int)listIndex,
            isSize,
            (long)pos,
            (int)cbRequested,
            capturedRevision, generation, lockId, selection, callback);
    }

    private async Task ServeLocalFileContentsAsync(
        uint streamId,
        int fileIndex,
        bool querySizeOnly,
        long offset,
        int requestedCount,
        ulong expectedRevision, long generation, uint? lockId, FileSelection? selection,
        HvRdpLocalFileReadCallback callback)
    {
        byte[]? resultBytes = null;
        try
        {
            resultBytes = await callback(fileIndex, querySizeOnly, offset, requestedCount, CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            resultBytes = null;
        }

        byte[] pdu;
        ushort chId;
        lock (_gate)
        {
            _activeLocalFileReads = Math.Max(0, _activeLocalFileReads - 1);
            chId = _channelId;

            if (generation != _connectionGeneration) return;
            bool validResult = IsAvailableLocked &&
                (lockId is uint id ? _lockedFiles.TryGetValue(id, out var current) && ReferenceEquals(selection, current)
                    : _localFilesActive && _localFilesRevision == expectedRevision) &&
                resultBytes is not null &&
                               (querySizeOnly ? resultBytes.Length == 8 : resultBytes.Length <= requestedCount);

            pdu = validResult
                ? BuildFileContentsResponsePdu(streamId, CbResponseOk, resultBytes!)
                : BuildFileContentsResponsePdu(streamId, CbResponseFail, ReadOnlySpan<byte>.Empty);
        }

        if (chId != 0)
            _staticMux.SendChannelPdu(chId, pdu);
    }

    private void HandleServerFileContentsResponse(ushort msgFlags, ReadOnlySpan<byte> body)
    {
        bool ok = (msgFlags & CbResponseOk) != 0 && (msgFlags & CbResponseFail) == 0;
        if (body.Length < 4)
        {
            if (!ok)
                return;
            throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Truncated CB_FILECONTENTS_RESPONSE.");
        }

        uint streamId = BinaryPrimitives.ReadUInt32LittleEndian(body[0..4]);
        ReadOnlySpan<byte> data = body[4..];
        if (data.Length > HvRdpLimits.MaxFileChunkBytes)
            throw new HvRdpProtocolException(HvRdpErrorCode.QuotaExceeded, $"CB_FILECONTENTS_RESPONSE payload ({data.Length}) exceeds {HvRdpLimits.MaxFileChunkBytes}.");

        PendingRemoteFileOperation? op;
        byte[]? unlockPdu = null;
        byte[]? deferredListPdu = null;
        ushort chId = 0;
        lock (_gate)
        {
            if (!CompleteRemoteStreamLocked(streamId, (ulong)Environment.TickCount64, out op, out unlockPdu, out deferredListPdu, out chId))
                return;
        }

        if (chId != 0)
        {
            if (unlockPdu is not null)
                _staticMux.SendChannelPdu(chId, unlockPdu);
            if (deferredListPdu is not null)
                _staticMux.SendChannelPdu(chId, deferredListPdu);
        }

        if (!ok)
        {
            op!.Tcs.TrySetException(new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, $"Remote failed CB_FILECONTENTS_RESPONSE for stream {streamId}."));
            return;
        }

        if (data.Length > op!.Limit || (op.Flags == FileContentsSize && data.Length != 8))
        {
            op.Tcs.TrySetException(new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, $"Remote returned {data.Length} bytes for FILECONTENTS_SIZE."));
            return;
        }

        op.Tcs.TrySetResult(data.ToArray());
    }

    private async Task<byte[]> IssueRemoteFileContentsRequestAsync(
        uint epoch,
        int fileIndex,
        uint dwFlags,
        long offset,
        int requestedCount,
        CancellationToken cancellationToken)
    {
        var tcs = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        uint streamId;
        long generation;
        ushort chId;
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            if (!IsAvailableLocked || !_streamFileClipEnabled)
                throw new HvRdpProtocolException(HvRdpErrorCode.ChannelError, "Streaming file clipboard is not available.");
            if (epoch == 0 || epoch != _remoteEpoch || _remoteFiles is null)
                throw new HvRdpProtocolException(HvRdpErrorCode.ChannelError, "Remote file clipboard epoch is stale or inactive.");
            if ((uint)fileIndex >= (uint)_remoteFiles.Count || _remoteFiles[fileIndex].IsDirectory)
                throw new ArgumentOutOfRangeException(nameof(fileIndex), "Invalid or directory remote file index.");
            // Older readers seek using only the signed low word. Reject before assigning a
            // stream ID or pinning the selection, even if the descriptor reports a 64-bit size.
            if (dwFlags == FileContentsRange && !_peerSupportsHugeFiles && offset > int.MaxValue)
                throw new HvRdpProtocolException(HvRdpErrorCode.ChannelError,
                    "The clipboard peer did not negotiate huge file support for this offset.");
            if (_pendingRemoteStreams.Count >= HvRdpLimits.MaxConcurrentFileStreams)
                throw new HvRdpProtocolException(HvRdpErrorCode.QuotaExceeded, $"Concurrent remote file streams cannot exceed {HvRdpLimits.MaxConcurrentFileStreams}.");

            do
            {
                streamId = _nextRemoteStreamId++;
                if (streamId == 0)
                    streamId = _nextRemoteStreamId++;
            }
            while (_pendingRemoteStreams.ContainsKey(streamId));

            uint lockId = _activeRemoteLock?.Id ?? 0u;
            bool pin = lockId != 0;
            if (pin)
                _activeRemoteLock!.InFlight++;

            generation = _connectionGeneration;
            _pendingRemoteStreams[streamId] = new(epoch, dwFlags, lockId, requestedCount, tcs);
            chId = _channelId;

            Span<byte> body = stackalloc byte[pin ? 28 : 24];
            BinaryPrimitives.WriteUInt32LittleEndian(body[0..4], streamId);
            BinaryPrimitives.WriteUInt32LittleEndian(body[4..8], (uint)fileIndex);
            BinaryPrimitives.WriteUInt32LittleEndian(body[8..12], dwFlags);
            BinaryPrimitives.WriteUInt32LittleEndian(body[12..16], (uint)((ulong)offset & 0xFFFFFFFFUL));
            BinaryPrimitives.WriteUInt32LittleEndian(body[16..20], (uint)((ulong)offset >> 32));
            BinaryPrimitives.WriteUInt32LittleEndian(body[20..24], (uint)requestedCount);
            if (pin)
                BinaryPrimitives.WriteUInt32LittleEndian(body[24..], lockId);

            try
            {
                _staticMux.SendChannelPdu(chId, BuildPacket(CbFileContentsRequest, 0, body));
            }
            catch
            {
                _pendingRemoteStreams.Remove(streamId);
                if (pin && _remoteLocks.TryGetValue(lockId, out RemoteLockState? ls))
                    ls.InFlight = Math.Max(0, ls.InFlight - 1);
                throw;
            }
        }

        try
        {
            return await tcs.Task.WaitAsync(TimeSpan.FromMilliseconds(RemoteRequestTimeoutMs), cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            throw new HvRdpProtocolException(HvRdpErrorCode.ChannelError, "File clipboard read timed out.");
        }
        finally
        {
            byte[]? unlockPdu = null;
            byte[]? deferredListPdu = null;
            ushort finishChId = 0;
            lock (_gate)
            {
                if (generation == _connectionGeneration)
                    CompleteRemoteStreamLocked(streamId, (ulong)Environment.TickCount64, out _, out unlockPdu, out deferredListPdu, out finishChId);
            }

            if (finishChId != 0)
            {
                if (unlockPdu is not null)
                    _staticMux.SendChannelPdu(finishChId, unlockPdu);
                if (deferredListPdu is not null)
                    _staticMux.SendChannelPdu(finishChId, deferredListPdu);
            }
        }
    }

    private static byte[] BuildLockPacket(ushort msgType, uint clipDataId)
    {
        Span<byte> body = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(body, clipDataId);
        return BuildPacket(msgType, 0, body);
    }

    private byte[]? RetireActiveRemoteLockLocked()
    {
        if (_activeRemoteLock is not { } active)
            return null;

        active.Active = false;
        _activeRemoteLock = null;
        if (active.InFlight > 0)
            return null;

        _remoteLocks.Remove(active.Id);
        return BuildLockPacket(CbUnlockClipData, active.Id);
    }

    private bool CompleteRemoteStreamLocked(
        uint streamId,
        ulong nowTickMs,
        out PendingRemoteFileOperation? op,
        out byte[]? unlockPdu,
        out byte[]? deferredListPdu,
        out ushort chId)
    {
        unlockPdu = null;
        deferredListPdu = null;
        chId = _channelId;

        if (!_pendingRemoteStreams.Remove(streamId, out op))
            return false;

        if (op.LockId != 0 && _remoteLocks.TryGetValue(op.LockId, out RemoteLockState? ls))
        {
            ls.InFlight = Math.Max(0, ls.InFlight - 1);
            if (!ls.Active && ls.InFlight == 0)
            {
                _remoteLocks.Remove(ls.Id);
                unlockPdu = BuildLockPacket(CbUnlockClipData, ls.Id);
            }
        }

        if (_pendingRemoteStreams.Count == 0 && _announceAgain && !_waitingListAck && IsAvailableLocked &&
            (_pendingFileAnnounceAck is null || _expiredListReplies == 0))
        {
            _announceAgain = false;
            deferredListPdu = BuildCurrentLocalFormatListPduLocked(out int numFormats);
            if (numFormats > 0) MarkListSentLocked(nowTickMs);
        }

        return true;
    }

    private static byte[] BuildFileContentsResponsePdu(uint streamId, ushort flags, ReadOnlySpan<byte> payload)
    {
        byte[] packet = new byte[8 + 4 + payload.Length];
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(0, 2), CbFileContentsResponse);
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(2, 2), flags);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(4, 4), (uint)(4 + payload.Length));
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(8, 4), streamId);
        if (!payload.IsEmpty)
            payload.CopyTo(packet.AsSpan(12));
        return packet;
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
        for (uint i = 0; i < cItems; i++)
        {
            ReadOnlySpan<byte> slot = body.Slice(4 + (int)i * HvRdpLimits.FileDescriptorEntryBytes, HvRdpLimits.FileDescriptorEntryBytes);
            uint flags = BinaryPrimitives.ReadUInt32LittleEndian(slot[0..4]);
            uint attrs = BinaryPrimitives.ReadUInt32LittleEndian(slot[36..40]);
            bool isDir = (flags & FdAttributes) != 0 && (attrs & FileAttributeDirectory) != 0;

            string rawName = DecodeNullTerminatedUtf16(slot.Slice(72, 520));
            if (!TryNormalizeSafeRelativePath(rawName, isDir, out string safePath))
                return false;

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

}

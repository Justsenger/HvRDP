using System.Buffers.Binary;

namespace HvRDP.Channels;

internal sealed partial class CliprdrChannel
{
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
        StaticChannelMux binding;
        long generation;
        uint? lockId = body.Length == 28 ? BinaryPrimitives.ReadUInt32LittleEndian(body[24..]) : null;
        CancellationToken token;
        FileSelection? selection = null;

        lock (_gate)
        {
            chId = _channelId;
            binding = _staticMux;
            generation = _connectionGeneration;
            token = _connectionToken;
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
            capturedRevision, generation, lockId, selection, callback, binding, token);
    }

    private async Task ServeLocalFileContentsAsync(
        uint streamId,
        int fileIndex,
        bool querySizeOnly,
        long offset,
        int requestedCount,
        ulong expectedRevision, long generation, uint? lockId, FileSelection? selection,
        HvRdpLocalFileReadCallback callback, StaticChannelMux binding, CancellationToken token)
    {
        byte[]? resultBytes = null;
        try
        {
            resultBytes = await callback(fileIndex, querySizeOnly, offset, requestedCount, token).ConfigureAwait(false);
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
            binding.SendChannelPdu(chId, pdu);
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
        if (op.Flags == FileContentsSize)
        {
            ulong reportedSize = BinaryPrimitives.ReadUInt64LittleEndian(data);
            if (reportedSize > long.MaxValue)
            {
                op.Tcs.TrySetException(new HvRdpProtocolException(HvRdpErrorCode.QuotaExceeded, "Remote file size exceeds Int64.MaxValue."));
                return;
            }
            if (op.DeclaredSize is long declared && (long)reportedSize > declared)
            {
                op.Tcs.TrySetException(new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, $"Remote FILECONTENTS_SIZE ({reportedSize}) exceeds declared size ({declared})."));
                return;
            }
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
        StaticChannelMux binding;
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

            binding = _staticMux;
            generation = _connectionGeneration;
            _pendingRemoteStreams[streamId] = new(epoch, dwFlags, lockId, requestedCount, _remoteFiles[fileIndex].FileSize, tcs);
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
                    binding.SendChannelPdu(finishChId, unlockPdu);
                if (deferredListPdu is not null)
                    binding.SendChannelPdu(finishChId, deferredListPdu);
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
}

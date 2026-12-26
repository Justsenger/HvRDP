using System.Buffers;
using System.Buffers.Binary;
using System.Text;

namespace HvRDP.Channels;

internal sealed partial class CliprdrChannel
{
    public bool SetClipboard(HvRdpClipboardSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        var items = new Dictionary<uint, byte[]>(6);
        int remaining = HvRdpLimits.MaxClipboardSnapshotBytes;
        bool Add(uint id, ReadOnlyMemory<byte>? value, bool terminate = false)
        {
            if (value is not { } data) return true;
            if (data.IsEmpty || data.Length > HvRdpLimits.MaxClipboardItemBytes) return false;
            int length = data.Length + (terminate && data.Span[^1] != 0 ? 1 : 0);
            if (length > HvRdpLimits.MaxClipboardItemBytes || length > remaining) return false;
            var copy = new byte[length];
            data.Span.CopyTo(copy);
            remaining -= length;
            items.Add(id, copy);
            return true;
        }

        if (snapshot.Text is { } text)
        {
            if (text.Length >= HvRdpLimits.MaxClipboardItemBytes / 2 || text.Contains('\0')) return false;
            byte[] bytes = Encoding.Unicode.GetBytes(text + "\0");
            remaining -= bytes.Length;
            items.Add(CfUnicodeText, bytes);
        }
        if (!Add(LocalFormatPng, snapshot.PngBytes) || !Add(CfDibV5, snapshot.DibV5Bytes) ||
            !Add(CfDib, snapshot.DibBytes) || !Add(LocalFormatHtml, snapshot.HtmlBytes, true) ||
            !Add(LocalFormatRtf, snapshot.RtfBytes, true))
            return false;

        byte[]? pduToSend = null;
        byte[]? unlockPdu = null;
        ushort chId = 0;
        TaskCompletionSource<bool>? supersededFileAck = null;

        StaticChannelMux binding;
        lock (_gate)
        {
            binding = _staticMux;
            if (!IsAvailableLocked)
                return false;

            _localSelectionRevision++;
            _localData = items;

            // Local clipboard set revokes active local file list & invalidates any in-flight remote clipboard fetch.
            _localFilesActive = false;
            _localFilesAcked = false;
            _localFgdBytes = null;
            _localFiles = null;
            _localFileCallback = null;
            supersededFileAck = _pendingFileAnnounceAck;
            _pendingFileAnnounceAck = null;

            _remoteAdvGeneration++;
            _queuedRemoteRequests.Clear();
            ResetStagedSnapshotLocked();
            _remoteFiles = null;
            unlockPdu = RetireActiveRemoteLockLocked();

            ulong now = (ulong)Environment.TickCount64;
            chId = _channelId;
            // Defer CB_FORMAT_LIST while locked remote file streams are in flight: Win11 24H2+ rdpclip.exe
            // transitions to CB_STATE_LOCAL_CLIPBOARD_OWNER on incoming CB_FORMAT_LIST and rejects queued
            // CB_FILECONTENTS_REQUESTs on its worker thread before LookupReader.
            if (_waitingListAck || _pendingRemoteStreams.Count > 0)
            {
                _announceAgain = true;
            }
            else
            {
                pduToSend = BuildCurrentLocalFormatListPduLocked(out int numFormats);
                if (numFormats > 0) MarkListSentLocked(now);
            }
        }

        supersededFileAck?.TrySetResult(false);

        if (chId != 0)
        {
            if (unlockPdu is not null)
                binding.SendChannelPdu(chId, unlockPdu);
            if (pduToSend is not null)
                binding.SendChannelPdu(chId, pduToSend);
        }

        _signalDispatcher();
        return true;
    }

    private void HandleClipCaps(ReadOnlySpan<byte> body)
    {
        if (body.Length < 4)
            throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Truncated CB_CLIP_CAPS.");

        ushort cSets = BinaryPrimitives.ReadUInt16LittleEndian(body[0..2]);
        ReadOnlySpan<byte> s = body[4..];

        for (int i = 0; i < cSets; i++)
        {
            if (s.Length < 4)
                throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Truncated capability set header in CB_CLIP_CAPS.");

            ushort setType = BinaryPrimitives.ReadUInt16LittleEndian(s[0..2]);
            ushort setLen = BinaryPrimitives.ReadUInt16LittleEndian(s[2..4]);
            if (setLen < 4 || setLen > s.Length)
                throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Invalid capability set length in CB_CLIP_CAPS.");

            if (setType == CbCapsTypeGeneral)
            {
                if (setLen < 12)
                    throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Truncated CB_CAPSTYPE_GENERAL.");

                uint generalFlags = BinaryPrimitives.ReadUInt32LittleEndian(s[8..12]);
                lock (_gate)
                {
                    _capsReceived = true;
                    _useLongFormatNames = (generalFlags & CbUseLongFormatNames) != 0;
                    _canLock = (generalFlags & CbCanLockClipData) != 0;
                    _streamFileClipEnabled = (generalFlags & CbStreamFileClipEnabled) != 0;
                    _peerSupportsHugeFiles = (generalFlags & CbHugeFileSupportEnabled) != 0;
                }
            }

            s = s[setLen..];
        }
    }

    private void HandleMonitorReady(ulong nowTickMs)
    {
        byte[]? capsPdu = null;
        byte[]? initialListPdu = null;
        ushort chId = 0;
        bool signal = false;

        lock (_gate)
        {
            if (!_isConnected)
                return;

            // If quarantined by an unanswered request slot, a repeated MonitorReady must NOT clear quarantine!
            if (_remoteTimedOut || _monitorReady)
                return;

            if (!_capsReceived)
            {
                _useLongFormatNames = false;
                _canLock = false;
                _streamFileClipEnabled = false;
                _peerSupportsHugeFiles = false;
            }

            _monitorReady = true;
            _waitingListAck = false;
            _announceAgain = false;
            chId = _channelId;

            capsPdu = BuildClientClipCapsPdu();
            initialListPdu = BuildCurrentLocalFormatListPduLocked(out int numFormats);
            if (numFormats > 0) MarkListSentLocked(nowTickMs);

            signal = UpdateAvailabilityEventLocked();
        }

        if (chId != 0)
        {
            if (capsPdu is not null)
                _staticMux.SendChannelPdu(chId, capsPdu);
            if (initialListPdu is not null)
                _staticMux.SendChannelPdu(chId, initialListPdu);
        }

        _onMonitorReady?.Invoke();

        if (signal)
            _signalDispatcher();
    }

    private void HandleServerFormatList(ushort msgFlags, ReadOnlySpan<byte> body, ulong nowTickMs)
    {
        bool longNames;
        lock (_gate)
        {
            longNames = _useLongFormatNames;
        }

        if (!TryParseFormatList(body, msgFlags, longNames, out List<(uint FormatId, string? Name)> formats))
            throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Malformed server CB_FORMAT_LIST.");

        byte[] ackPdu = BuildPacket(CbFormatListResponse, CbResponseOk, ReadOnlySpan<byte>.Empty);
        byte[]? firstReqPdu = null;
        byte[]? unlockPdu = null;
        ushort chId;
        TaskCompletionSource<bool>? supersededLocalFileAck = null;
        List<TaskCompletionSource<byte[]>> cancelledRemoteStreams = [];

        lock (_gate)
        {
            chId = _channelId;

            // Server took clipboard ownership: revoke active local file paste & invalidate older remote streams.
            if (_localFilesActive)
            {
                _localFilesActive = false;
                _localFilesAcked = false;
                _localFilesRevision++;
                supersededLocalFileAck = _pendingFileAnnounceAck;
                _pendingFileAnnounceAck = null;
            }

            _localFiles = null;
            _localFgdBytes = null;
            _localFileCallback = null;
            _localData.Clear();
            _advertisedFiles = null;
            _announceAgain = false;
            if (++_remoteEpoch == 0)
                ++_remoteEpoch;
            _pendingEvents.Enqueue(new PendingUiEvent(PendingUiEventKind.Reset, false, null, default, _remoteEpoch));
            _remoteFiles = null;
            unlockPdu = RetireActiveRemoteLockLocked();
            foreach (var (streamId, op) in _pendingRemoteStreams)
            {
                if (op.Locked) continue;
                cancelledRemoteStreams.Add(op.Tcs);
                _pendingRemoteStreams.Remove(streamId);
            }

            _remoteAdvGeneration++;
            uint gen = _remoteAdvGeneration;
            _queuedRemoteRequests.Clear();
            ResetStagedSnapshotLocked();

            foreach (var format in s_formats)
            {
                foreach (var (id, name) in formats)
                {
                    if (format.Name is null ? id != format.Id || !string.IsNullOrEmpty(name)
                        : !string.Equals(name, format.Name, StringComparison.OrdinalIgnoreCase))
                        continue;
                    _queuedRemoteRequests.Enqueue(new(format.Target, id, gen));
                    break;
                }
            }
            _stagingGeneration = gen;
            _stagedHasDataFormats = _queuedRemoteRequests.Count != 0;
            if (EnableRemoteFileLists && _streamFileClipEnabled)
            {
                foreach (var (id, name) in formats)
                {
                    if (!string.Equals(name, FileGroupDescriptorWName, StringComparison.OrdinalIgnoreCase)) continue;
                    _queuedRemoteRequests.Enqueue(new(RemoteRequestTarget.FileGroupDescriptorW, id, gen));
                    break;
                }
            }

            if (!_remoteInFlight && !_remoteTimedOut && _queuedRemoteRequests.Count > 0)
            {
                firstReqPdu = DequeueNextFormatRequestLocked(nowTickMs);
            }
        }

        _signalDispatcher();
        supersededLocalFileAck?.TrySetResult(false);
        foreach (TaskCompletionSource<byte[]> tcs in cancelledRemoteStreams)
            tcs.TrySetException(new HvRdpProtocolException(HvRdpErrorCode.Cancelled, "Remote clipboard format list changed."));

        if (chId != 0)
        {
            if (unlockPdu is not null)
                _staticMux.SendChannelPdu(chId, unlockPdu);
            _staticMux.SendChannelPdu(chId, ackPdu);
            if (firstReqPdu is not null)
                _staticMux.SendChannelPdu(chId, firstReqPdu);
        }
    }

    private void HandleServerFormatListResponse(ushort msgFlags, ulong nowTickMs)
    {
        byte[]? coalescedListPdu = null;
        ushort chId = 0;
        TaskCompletionSource<bool>? fileAck = null;
        bool ok = (msgFlags & CbResponseOk) != 0 && (msgFlags & CbResponseFail) == 0;

        lock (_gate)
        {
            if (_expiredListReplies > 0)
            {
                _expiredListReplies--;
                if (_expiredListReplies > 0 || _waitingListAck) return;
            }
            else
            {
                if (!_waitingListAck) return;
                _waitingListAck = false;
                if (_sentFileAck is not null && _sentFileAck == _pendingFileAnnounceAck)
                {
                    fileAck = _sentFileAck;
                    _pendingFileAnnounceAck = null;
                    _localFilesAcked = ok && _localFilesActive;
                }
                _sentFileAck = null;
            }

            if (_announceAgain && IsAvailableLocked && _pendingRemoteStreams.Count == 0)
            {
                _announceAgain = false;
                coalescedListPdu = BuildCurrentLocalFormatListPduLocked(out int numFormats);
                chId = _channelId;
                if (numFormats > 0) MarkListSentLocked(nowTickMs);
            }
        }

        if (coalescedListPdu is not null && chId != 0)
            _staticMux.SendChannelPdu(chId, coalescedListPdu);

        fileAck?.TrySetResult(ok);
        if (coalescedListPdu is not null) _signalDispatcher();
    }

    private byte[] DequeueNextFormatRequestLocked(ulong nowTickMs)
    {
        PendingRemoteRequest next = _queuedRemoteRequests.Dequeue();
        _inFlightRequest = next;
        _remoteInFlight = true;
        _remoteRequestSentAtMs = nowTickMs;

        Span<byte> reqBody = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(reqBody, next.FormatId);
        return BuildPacket(CbFormatDataRequest, 0, reqBody);
    }

    private byte[] BuildCurrentLocalFormatListPduLocked(out int numFormats)
    {
        Span<(uint Id, string? Name)> entries = [default, default, default, default, default, default];
        _advertisedFiles = null;
        int count = 0;

        if (_localFilesActive && _localFgdBytes is not null)
        {
            _advertisedFiles = new(_localFiles!, _localFileCallback!);
            entries[count++] = (LocalFormatFileGroupDescriptorW, FileGroupDescriptorWName);
            entries[count++] = (LocalFormatFileContents, FileContentsName);
        }
        else
        {
            foreach (var format in s_formats)
                if (_localData.ContainsKey(format.Id))
                    entries[count++] = (format.Id, format.Name);
        }

        numFormats = count;
        if (count == 0)
            return BuildPacket(CbFormatList, 0, ReadOnlySpan<byte>.Empty);

        bool ascii = false;
        if (!_useLongFormatNames)
        {
            for (int i = 0; i < count; i++)
                ascii |= entries[i].Name is { Length: > 15 };
        }
        var writer = new ArrayBufferWriter<byte>(count * 48);
        for (int i = 0; i < count; i++)
        {
            var (id, name) = entries[i];
            if (_useLongFormatNames)
            {
                int nameChars = name?.Length ?? 0;
                int entryBytes = 4 + (nameChars + 1) * 2;
                Span<byte> dst = writer.GetSpan(entryBytes);
                BinaryPrimitives.WriteUInt32LittleEndian(dst[0..4], id);
                if (nameChars > 0)
                    _ = Encoding.Unicode.GetBytes(name.AsSpan(), dst.Slice(4, nameChars * 2));
                BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(4 + nameChars * 2, 2), 0);
                writer.Advance(entryBytes);
            }
            else
            {
                Span<byte> dst = writer.GetSpan(36);
                dst[..36].Clear();
                BinaryPrimitives.WriteUInt32LittleEndian(dst[0..4], id);
                if (!string.IsNullOrEmpty(name))
                {
                    if (ascii)
                    {
                        if (name.Length > 31 || name.Any(ch => ch > 127))
                            throw new HvRdpProtocolException(HvRdpErrorCode.ChannelError, "Short clipboard name cannot be represented.");
                        _ = Encoding.ASCII.GetBytes(name.AsSpan(), dst.Slice(4, 32));
                    }
                    else
                        _ = Encoding.Unicode.GetBytes(name.AsSpan(), dst.Slice(4, 32));
                }
                writer.Advance(36);
            }
        }

        return BuildPacket(CbFormatList, ascii ? CbAsciiNames : (ushort)0, writer.WrittenSpan);
    }

    private static byte[] BuildClientClipCapsPdu()
    {
        Span<byte> body = stackalloc byte[16];
        BinaryPrimitives.WriteUInt16LittleEndian(body[0..2], 1); // cCapabilitiesSets = 1
        BinaryPrimitives.WriteUInt16LittleEndian(body[2..4], 0); // pad1
        BinaryPrimitives.WriteUInt16LittleEndian(body[4..6], CbCapsTypeGeneral);
        BinaryPrimitives.WriteUInt16LittleEndian(body[6..8], 12);
        BinaryPrimitives.WriteUInt32LittleEndian(body[8..12], CbCapsVersion2);
        BinaryPrimitives.WriteUInt32LittleEndian(
            body[12..16],
            CbUseLongFormatNames | CbStreamFileClipEnabled | CbFileClipNoFilePaths | CbCanLockClipData | CbHugeFileSupportEnabled);
        return BuildPacket(CbClipCaps, 0, body);
    }
}

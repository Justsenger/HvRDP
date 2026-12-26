using System.Buffers.Binary;
using System.Text;

namespace HvRDP.Channels;

internal sealed partial class CliprdrChannel
{
    private void HandleServerFormatDataRequest(ReadOnlySpan<byte> body)
    {
        if (body.Length < 4)
            throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Truncated CB_FORMAT_DATA_REQUEST.");

        uint requestedFormatId = BinaryPrimitives.ReadUInt32LittleEndian(body[0..4]);
        byte[] responsePdu;
        ushort chId;

        lock (_gate)
        {
            chId = _channelId;
            byte[]? payload = null;

            if (IsAvailableLocked)
            {
                if (_localFilesActive && requestedFormatId == LocalFormatFileGroupDescriptorW)
                    payload = _localFgdBytes;
                else if (!_localFilesActive)
                    _localData.TryGetValue(requestedFormatId, out payload);
            }

            responsePdu = payload is not null
                ? BuildPacket(CbFormatDataResponse, CbResponseOk, payload)
                : BuildPacket(CbFormatDataResponse, CbResponseFail, ReadOnlySpan<byte>.Empty);
        }

        if (chId != 0)
            _staticMux.SendChannelPdu(chId, responsePdu);
    }

    private void HandleServerFormatDataResponse(ushort msgFlags, ReadOnlySpan<byte> body, ulong nowTickMs)
    {
        if (body.Length > HvRdpLimits.MaxClipboardItemBytes)
            throw new HvRdpProtocolException(HvRdpErrorCode.QuotaExceeded, $"Server CB_FORMAT_DATA_RESPONSE ({body.Length}) exceeds {HvRdpLimits.MaxClipboardItemBytes}.");

        byte[]? nextReqPdu = null;
        byte[]? unlockPdu = null;
        byte[]? lockPdu = null;
        HvRdpRemoteFileList? publish = null;
        uint lockToPublish = 0;
        long connection = 0;
        uint generation = 0;
        ushort chId = 0;
        bool signal = false;
        bool succeeded = (msgFlags & CbResponseOk) != 0 && (msgFlags & CbResponseFail) == 0;

        lock (_gate)
        {
            chId = _channelId;
            if (!_remoteInFlight)
                return;

            PendingRemoteRequest completed = _inFlightRequest;
            _remoteInFlight = false;
            _inFlightRequest = default;

            bool wasQuarantined = _remoteTimedOut;
            if (_remoteTimedOut)
            {
                _remoteTimedOut = false;
                if (UpdateAvailabilityEventLocked())
                    signal = true;
            }

            // Discard late reply if quarantined or superseded by a newer remote format list or local selection!
            if (!wasQuarantined && completed.AdvertisementGeneration == _remoteAdvGeneration)
            {
                if (completed.Target == RemoteRequestTarget.FileGroupDescriptorW)
                {
                    if (succeeded && TryParseRemoteFileGroupDescriptorW(body, out List<HvRdpFileDescriptor> entries) && entries.Count > 0)
                    {
                        connection = _connectionGeneration;
                        generation = _remoteAdvGeneration;
                        publish = new HvRdpRemoteFileList(_remoteEpoch, entries);
                        unlockPdu = RetireActiveRemoteLockLocked();
                        if (_canLock && IsAvailableLocked)
                        {
                            uint lockId;
                            do
                            {
                                lockId = _nextRemoteLockId++;
                                if (lockId == 0)
                                    lockId = _nextRemoteLockId++;
                            }
                            while (_remoteLocks.ContainsKey(lockId));

                            lockToPublish = lockId;
                            lockPdu = BuildLockPacket(CbLockClipData, lockId);
                        }
                    }
                }
                else if (succeeded && !body.IsEmpty)
                {
                    _stagedBytes += body.Length;
                    if (_stagedBytes > HvRdpLimits.MaxClipboardSnapshotBytes)
                        throw new HvRdpProtocolException(HvRdpErrorCode.QuotaExceeded, "Clipboard snapshot exceeds its byte budget.");
                    switch (completed.Target)
                    {
                        case RemoteRequestTarget.UnicodeText:
                            _stagedText = DecodeNullTerminatedUtf16(body);
                            break;
                        case RemoteRequestTarget.Png:
                            _stagedPng = body.ToArray();
                            break;
                        case RemoteRequestTarget.DibV5:
                            _stagedDibV5 = body.ToArray();
                            break;
                        case RemoteRequestTarget.Rtf:
                            _stagedRtf = TrimTrailingNullByte(body);
                            break;
                        case RemoteRequestTarget.Dib:
                            if (!body.IsEmpty)
                                _stagedDib = body.ToArray();
                            break;
                        case RemoteRequestTarget.Html:
                            if (!body.IsEmpty)
                                _stagedHtml = TrimTrailingNullByte(body);
                            break;
                    }
                }

                bool moreDataFormats = false;
                foreach (PendingRemoteRequest pending in _queuedRemoteRequests)
                {
                    if (pending.AdvertisementGeneration == _remoteAdvGeneration &&
                        pending.Target != RemoteRequestTarget.FileGroupDescriptorW)
                    {
                        moreDataFormats = true;
                        break;
                    }
                }

                if (_stagedHasDataFormats && !moreDataFormats && completed.Target != RemoteRequestTarget.FileGroupDescriptorW)
                {
                    var snap = new HvRdpClipboardSnapshot(_stagedText, Optional(_stagedDib), Optional(_stagedHtml),
                        Optional(_stagedDibV5), Optional(_stagedPng), Optional(_stagedRtf));
                    ResetStagedSnapshotLocked();
                    if (!snap.IsEmpty)
                    {
                        _pendingEvents.Enqueue(new PendingUiEvent(PendingUiEventKind.Clipboard, false, snap, default));
                        signal = true;
                    }
                }
            }

            if (IsAvailableLocked && _queuedRemoteRequests.Count > 0)
                nextReqPdu = DequeueNextFormatRequestLocked(nowTickMs);
        }

        if (chId != 0)
        {
            if (unlockPdu is not null)
                _staticMux.SendChannelPdu(chId, unlockPdu);
            if (lockPdu is not null)
                _staticMux.SendChannelPdu(chId, lockPdu);
            if (publish is { } files)
            {
                bool retire = false;
                lock (_gate)
                {
                    if (_connectionGeneration != connection || _channelId != chId) return;
                    if (generation == _remoteAdvGeneration && files.Epoch == _remoteEpoch && IsAvailableLocked)
                    {
                        if (lockToPublish != 0)
                        {
                            _activeRemoteLock = new RemoteLockState(lockToPublish);
                            _remoteLocks[lockToPublish] = _activeRemoteLock;
                        }
                        _remoteFiles = files.Entries;
                        _pendingEvents.Enqueue(new PendingUiEvent(PendingUiEventKind.Files, false, null, files));
                        signal = true;
                    }
                    else retire = lockToPublish != 0;
                }
                if (retire)
                    _staticMux.SendChannelPdu(chId, BuildLockPacket(CbUnlockClipData, lockToPublish));
            }
            if (nextReqPdu is not null)
                _staticMux.SendChannelPdu(chId, nextReqPdu);
        }

        if (signal)
            _signalDispatcher();
    }

    public static byte[] BuildPacket(ushort msgType, ushort msgFlags, ReadOnlySpan<byte> body)
    {
        byte[] packet = new byte[8 + body.Length];
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(0, 2), msgType);
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(2, 2), msgFlags);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(4, 4), (uint)body.Length);
        if (!body.IsEmpty)
            body.CopyTo(packet.AsSpan(8));
        return packet;
    }

    internal static bool TryParseFormatList(
        ReadOnlySpan<byte> body,
        ushort msgFlags,
        bool useLongFormatNames,
        out List<(uint FormatId, string? Name)> formats)
    {
        formats = [];
        if (body.IsEmpty)
            return true;

        bool ascii = !useLongFormatNames && (msgFlags & CbAsciiNames) != 0;
        ReadOnlySpan<byte> s = body;

        if (!useLongFormatNames)
        {
            while (s.Length >= 36)
            {
                uint id = BinaryPrimitives.ReadUInt32LittleEndian(s[0..4]);
                ReadOnlySpan<byte> nameBytes = s.Slice(4, 32);
                s = s[36..];

                string? name = ascii
                    ? DecodeBoundedAscii(nameBytes)
                    : DecodeBoundedUtf16(nameBytes);

                formats.Add((id, string.IsNullOrEmpty(name) ? null : name));
                if (formats.Count > 1024)
                    return false;
            }
            return s.IsEmpty;
        }

        while (s.Length >= 4)
        {
            uint id = BinaryPrimitives.ReadUInt32LittleEndian(s[0..4]);
            s = s[4..];

            int wcharCount = 0;
            int maxWchars = s.Length / 2;
            while (wcharCount < maxWchars && BinaryPrimitives.ReadUInt16LittleEndian(s.Slice(wcharCount * 2, 2)) != 0)
                wcharCount++;

            if (wcharCount >= maxWchars)
                return false; // Missing UTF-16LE NUL terminator

            string? name = wcharCount > 0
                ? Encoding.Unicode.GetString(s[..(wcharCount * 2)])
                : null;

            s = s[((wcharCount + 1) * 2)..];
            formats.Add((id, name));
            if (formats.Count > 1024)
                return false;
        }

        return s.IsEmpty;
    }

    private static string DecodeNullTerminatedUtf16(ReadOnlySpan<byte> bytes)
    {
        int maxWchars = bytes.Length / 2;
        int count = 0;
        while (count < maxWchars && BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(count * 2, 2)) != 0)
            count++;
        return count == 0 ? string.Empty : Encoding.Unicode.GetString(bytes[..(count * 2)]);
    }

    private static string DecodeBoundedUtf16(ReadOnlySpan<byte> bytes) => DecodeNullTerminatedUtf16(bytes);

    private static string DecodeBoundedAscii(ReadOnlySpan<byte> bytes)
    {
        int nul = bytes.IndexOf((byte)0);
        int len = nul >= 0 ? nul : bytes.Length;
        return len == 0 ? string.Empty : Encoding.ASCII.GetString(bytes[..len]);
    }

    private static ReadOnlyMemory<byte>? Optional(byte[]? bytes)
        => bytes is null ? (ReadOnlyMemory<byte>?)null : bytes.AsMemory();

    private static byte[] TrimTrailingNullByte(ReadOnlySpan<byte> bytes)
    {
        int end = bytes.Length;
        while (end > 0 && bytes[end - 1] == 0)
            end--;
        return bytes[..end].ToArray();
    }
}

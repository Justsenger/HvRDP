namespace HvRDP.Channels;

internal sealed partial class CliprdrChannel
{
    public int CheckTimeoutsAndGetWaitMs(ulong nowTickMs)
    {
        byte[]? unWedgedListPdu = null;
        TaskCompletionSource<bool>? expired = null;
        ushort chId = 0;
        bool signal = false;
        int timeoutKind = 0;
        int expiredCount = 0;
        int waitMs = Timeout.Infinite;

        lock (_gate)
        {
            if (!_isConnected || !_monitorReady)
                return Timeout.Infinite;

            if (_waitingListAck)
            {
                ulong elapsed = nowTickMs >= _listAckSentAtMs ? nowTickMs - _listAckSentAtMs : 0;
                if (elapsed >= ListAckTimeoutMs)
                {
                    _waitingListAck = false;
                    _expiredListReplies++;
                    timeoutKind |= 1;
                    expiredCount = _expiredListReplies;
                    if (_sentFileAck is not null && _sentFileAck == _pendingFileAnnounceAck)
                    {
                        expired = _sentFileAck;
                        AbandonPendingFilesLocked();
                    }
                    _sentFileAck = null;
                    // Replies have no correlation ID. Do not send a file list until
                    // every expired slot has drained, even when the new list is queued.
                    if (_announceAgain && _pendingFileAnnounceAck is not null)
                        _queuedFileDeadline = nowTickMs + ListAckTimeoutMs;
                    else if (_announceAgain && !_remoteTimedOut && _pendingRemoteStreams.Count == 0)
                    {
                        _announceAgain = false;
                        unWedgedListPdu = BuildCurrentLocalFormatListPduLocked(out int numFormats);
                        chId = _channelId;
                        if (numFormats > 0)
                        {
                            MarkListSentLocked(nowTickMs);
                            waitMs = (int)ListAckTimeoutMs;
                        }
                    }
                }
                else
                {
                    waitMs = Math.Max(1, (int)(ListAckTimeoutMs - elapsed));
                }
            }

            if (_queuedFileDeadline != 0 && _pendingFileAnnounceAck is not null && _announceAgain)
            {
                if (nowTickMs >= _queuedFileDeadline)
                {
                    expired = _pendingFileAnnounceAck;
                    AbandonPendingFilesLocked();
                }
                else
                {
                    int remaining = (int)Math.Min(_queuedFileDeadline - nowTickMs, int.MaxValue);
                    waitMs = waitMs == Timeout.Infinite ? remaining : Math.Min(waitMs, remaining);
                }
            }

            if (_remoteInFlight && !_remoteTimedOut)
            {
                ulong elapsed = nowTickMs >= _remoteRequestSentAtMs ? nowTickMs - _remoteRequestSentAtMs : 0;
                if (elapsed >= RemoteRequestTimeoutMs)
                {
                    // Quarantine unanswered slot until a late response drains it.
                    _remoteTimedOut = true;
                    timeoutKind |= 2;
                    expiredCount = _expiredListReplies;
                    signal = UpdateAvailabilityEventLocked();
                }
                else
                {
                    int remWait = Math.Max(1, (int)(RemoteRequestTimeoutMs - elapsed));
                    waitMs = waitMs == Timeout.Infinite ? remWait : Math.Min(waitMs, remWait);
                }
            }
        }

        if (timeoutKind != 0)
        {
            IHvRdpDiagnosticSink.Report(
                _diagnostics,
                HvRdpDiagnosticKind.ClipboardTimeoutRecovered,
                HvRdpDiagnosticSeverity.Warning,
                state: timeoutKind,
                value: expiredCount);
        }
        expired?.TrySetResult(false);
        if (unWedgedListPdu is not null && chId != 0)
            _staticMux.SendChannelPdu(chId, unWedgedListPdu);

        if (signal)
            _signalDispatcher();

        return waitMs;
    }

    public void DrainPendingEventsOutsideLocks()
    {
        while (true)
        {
            PendingUiEvent evt;
            lock (_gate)
            {
                if (_pendingEvents.Count == 0)
                    break;
                evt = _pendingEvents.Dequeue();
            }

            switch (evt.Kind)
            {
                case PendingUiEventKind.Availability:
                    EventDispatch.Raise(AvailabilityChanged, evt.Available);
                    break;
                case PendingUiEventKind.Clipboard:
                    if (evt.Snapshot is not null)
                        EventDispatch.Raise(ClipboardReceived, evt.Snapshot);
                    break;
                case PendingUiEventKind.Reset:
                    EventDispatch.Raise(RemoteClipboardReset, evt.Epoch);
                    break;
                case PendingUiEventKind.Files:
                    EventDispatch.Raise(FilesReceived, evt.RemoteFiles);
                    break;
            }
        }
    }

    private void ResetStagedSnapshotLocked()
    {
        _stagingGeneration = 0;
        _stagedText = null;
        _stagedBytes = 0;
        _stagedPng = _stagedDibV5 = _stagedRtf = null;
        _stagedDib = null;
        _stagedHtml = null;
        _stagedHasDataFormats = false;
    }

    private bool UpdateAvailabilityEventLocked()
    {
        bool current = IsAvailableLocked;
        if (current == _lastPublishedAvailable)
            return false;

        _lastPublishedAvailable = current;
        _pendingEvents.Enqueue(new PendingUiEvent(PendingUiEventKind.Availability, current, null, default));
        return true;
    }
}

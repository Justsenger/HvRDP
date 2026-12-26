using System.Buffers;
using System.Buffers.Binary;
using System.Text;
using HvRDP.Protocol;

namespace HvRDP.Channels;

/// <summary>
/// (<c>cliprdr</c>) static virtual channel implementing <see cref="IHvRdpClipboardEndpoint"/>.
/// Features:
/// <list type="bullet">
/// <item>Immediate 0-format <c>CB_FORMAT_LIST</c> upon <c>CB_MONITOR_READY</c> so Guest→Host works on the first <c>Ctrl+C</c> without prior Host→Guest writes.</item>
/// <item>3s <c>waitingListAck</c> un-wedge &amp; burst coalescing; 30s no-ID <c>CB_FORMAT_DATA_REQUEST</c> quarantine preventing off-by-one format misattribution.</item>
/// <item>Bidirectional <c>CF_UNICODETEXT</c>, <c>CF_DIB</c>, <c>HTML Format</c>, and 64-bit streaming <c>FileGroupDescriptorW</c> + <c>FileContents</c> (<c>SIZE</c> &amp; <c>RANGE</c>).</item>
/// <item>Strict relative path sanitizer blocking traversal (<c>..</c>), absolute roots, drive/ADS colons (<c>:</c>), control chars, and Win32 reserved device names.</item>
/// </list>
/// </summary>
internal sealed partial class CliprdrChannel : IStaticChannelHandler, IHvRdpClipboardEndpoint
{
    public const ushort CbMonitorReady = 0x0001;
    public const ushort CbFormatList = 0x0002;
    public const ushort CbFormatListResponse = 0x0003;
    public const ushort CbFormatDataRequest = 0x0004;
    public const ushort CbFormatDataResponse = 0x0005;
    public const ushort CbTempDirectory = 0x0006;
    public const ushort CbClipCaps = 0x0007;
    public const ushort CbFileContentsRequest = 0x0008;
    public const ushort CbFileContentsResponse = 0x0009;
    public const ushort CbLockClipData = 0x000A;
    public const ushort CbUnlockClipData = 0x000B;

    public const ushort CbResponseOk = 0x0001;
    public const ushort CbResponseFail = 0x0002;
    public const ushort CbAsciiNames = 0x0004;

    public const ushort CbCapsTypeGeneral = 0x0001;
    public const uint CbCapsVersion2 = 0x00000002u;
    public const uint CbUseLongFormatNames = 0x00000002u;
    public const uint CbStreamFileClipEnabled = 0x00000004u;
    public const uint CbFileClipNoFilePaths = 0x00000008u;
    public const uint CbCanLockClipData = 0x00000010u;
    public const uint CbHugeFileSupportEnabled = 0x00000020u;

    public const uint CfDibV5 = 17;
    public const uint LocalFormatPng = 0xC004;
    public const uint LocalFormatRtf = 0xC005;
    public const uint CfDib = 8u;
    public const uint CfUnicodeText = 13u;
    public const uint LocalFormatHtml = 0xC001u;
    public const uint LocalFormatFileGroupDescriptorW = 0xC002u;
    public const uint LocalFormatFileContents = 0xC003u;

    public const uint FileContentsSize = 0x00000001u;
    public const uint FileContentsRange = 0x00000002u;

    public const uint FdAttributes = 0x00000004u;
    public const uint FdWriteTime = 0x00000020u;
    public const uint FdFileSize = 0x00000040u;
    public const uint FdShowProgressUi = 0x00004000u;

    public const uint FileAttributeDirectory = 0x00000010u;
    public const uint FileAttributeNormal = 0x00000080u;

    public const ulong ListAckTimeoutMs = 3_000UL;
    public const ulong RemoteRequestTimeoutMs = 30_000UL;

    private const string HtmlFormatName = "HTML Format";
    private const string FileGroupDescriptorWName = "FileGroupDescriptorW";
    private const string FileContentsName = "FileContents";

    private enum RemoteRequestTarget : byte
    {
        None = 0,
        UnicodeText = 1,
        Dib = 2,
        Html = 3,
        FileGroupDescriptorW = 4,
        Png, DibV5, Rtf,
    }

    private readonly record struct PendingRemoteRequest(RemoteRequestTarget Target, uint FormatId, uint AdvertisementGeneration);

    private sealed class PendingRemoteFileOperation(uint epoch, uint flags, uint lockId, int limit, TaskCompletionSource<byte[]> tcs)
    {
        public uint Epoch { get; } = epoch;
        public uint LockId { get; } = lockId;
        public bool Locked => LockId != 0;
        public int Limit { get; } = limit;
        public uint Flags { get; } = flags;
        public TaskCompletionSource<byte[]> Tcs { get; } = tcs;
    }

    private sealed class RemoteLockState(uint id)
    {
        public uint Id { get; } = id;
        public bool Active = true;
        public int InFlight;
    }

    private enum PendingUiEventKind : byte
    {
        Availability = 1,
        Clipboard = 2,
        Files = 3,
        Reset = 4,
    }

    private readonly record struct PendingUiEvent(
        PendingUiEventKind Kind,
        bool Available,
        HvRdpClipboardSnapshot? Snapshot,
        HvRdpRemoteFileList RemoteFiles,
        uint Epoch = 0);

    private readonly object _gate = new();
    private readonly StaticChannelMux _staticMux;
    private readonly Action _signalDispatcher;
    private readonly Func<bool> _injectPasteCtrlV;

    private ushort _channelId;
    private bool _isConnected;
    private bool _monitorReady;
    private bool _lastPublishedAvailable;

    private bool _capsReceived;
    private bool _useLongFormatNames;
    private bool _streamFileClipEnabled;
    private bool _peerSupportsHugeFiles;

    private int _enableRemoteFileLists;

    // Local clipboard / local streaming files ownership
    private ulong _localSelectionRevision;
    private static readonly (uint Id, string? Name, RemoteRequestTarget Target)[] Formats =
    [
        (LocalFormatPng, "PNG", RemoteRequestTarget.Png),
        (CfDibV5, null, RemoteRequestTarget.DibV5),
        (CfUnicodeText, null, RemoteRequestTarget.UnicodeText),
        (CfDib, null, RemoteRequestTarget.Dib),
        (LocalFormatHtml, HtmlFormatName, RemoteRequestTarget.Html),
        (LocalFormatRtf, "Rich Text Format", RemoteRequestTarget.Rtf),
    ];

    private Dictionary<uint, byte[]> _localData = [];
    private sealed record FileSelection(IReadOnlyList<HvRdpFileDescriptor> Files, HvRdpLocalFileReadCallback Read);
    private readonly Dictionary<uint, FileSelection> _lockedFiles = [];
    private FileSelection? _advertisedFiles;
    private bool _canLock;
    private long _connectionGeneration;

    private bool _localFilesActive;
    private bool _localFilesAcked;
    private ulong _localFilesRevision;
    private byte[]? _localFgdBytes;
    private IReadOnlyList<HvRdpFileDescriptor>? _localFiles;
    private HvRdpLocalFileReadCallback? _localFileCallback;
    private TaskCompletionSource<bool>? _pendingFileAnnounceAck;
    private int _activeLocalFileReads;

    // CB_FORMAT_LIST ack state & coalescing
    private bool _waitingListAck;
    private bool _announceAgain;
    private ulong _listAckSentAtMs;
    private TaskCompletionSource<bool>? _sentFileAck;
    private int _expiredListReplies;
    private ulong _queuedFileDeadline;

    private void MarkListSentLocked(ulong now)
    {
        _waitingListAck = true;
        _listAckSentAtMs = now;
        _sentFileAck = _pendingFileAnnounceAck;
        _queuedFileDeadline = 0;
    }

    private void AbandonPendingFilesLocked()
    {
        _pendingFileAnnounceAck = null;
        _localFilesActive = _localFilesAcked = _announceAgain = false;
        _advertisedFiles = null;
        _localFgdBytes = null;
        _localFiles = null;
        _localFileCallback = null;
        _queuedFileDeadline = 0;
    }

    // Remote advertisement & single-slot CB_FORMAT_DATA_REQUEST quarantine state
    private uint _remoteAdvGeneration;
    private uint _remoteEpoch;
    private bool _remoteInFlight;
    private bool _remoteTimedOut;
    private ulong _remoteRequestSentAtMs;
    private PendingRemoteRequest _inFlightRequest;
    private readonly Queue<PendingRemoteRequest> _queuedRemoteRequests = new(4);
    private uint _stagingGeneration;
    private string? _stagedText;
    private int _stagedBytes;
    private byte[]? _stagedPng, _stagedDibV5, _stagedRtf;
    private byte[]? _stagedDib;
    private byte[]? _stagedHtml;
    private bool _stagedHasDataFormats;

    // Remote streaming files state
    private IReadOnlyList<HvRdpFileDescriptor>? _remoteFiles;
    private uint _nextRemoteStreamId = 1;
    private uint _nextRemoteLockId = 1;
    private RemoteLockState? _activeRemoteLock;
    private readonly Dictionary<uint, RemoteLockState> _remoteLocks = new();
    private readonly Dictionary<uint, PendingRemoteFileOperation> _pendingRemoteStreams = new();

    private readonly Queue<PendingUiEvent> _pendingEvents = new(8);

    public CliprdrChannel(
        StaticChannelMux staticMux,
        Action signalDispatcher,
        Func<bool> injectPasteCtrlV,
        bool initialEnableRemoteFileLists = false)
    {
        _staticMux = staticMux;
        _signalDispatcher = signalDispatcher;
        _injectPasteCtrlV = injectPasteCtrlV;
        _enableRemoteFileLists = initialEnableRemoteFileLists ? 1 : 0;
    }

    public string Name => "cliprdr";

    public uint Options =>
        GccConference.ChannelOptionInitialized |
        GccConference.ChannelOptionEncryptRdp |
        GccConference.ChannelOptionCompressRdp |
        GccConference.ChannelOptionShowProtocol;

    public bool IsAvailable
    {
        get
        {
            lock (_gate)
                return IsAvailableLocked;
        }
    }

    public bool SupportsStreamingFiles
    {
        get
        {
            lock (_gate)
                return _isConnected && _monitorReady && _streamFileClipEnabled && !_remoteTimedOut;
        }
    }

    public bool EnableRemoteFileLists
    {
        get => Volatile.Read(ref _enableRemoteFileLists) != 0;
        set => Volatile.Write(ref _enableRemoteFileLists, value ? 1 : 0);
    }

    public event Action<bool>? AvailabilityChanged;
    public event Action<uint>? RemoteClipboardReset;
    public event Action<HvRdpClipboardSnapshot>? ClipboardReceived;
    public event Action<HvRdpRemoteFileList>? FilesReceived;

    private bool IsAvailableLocked => _isConnected && _monitorReady && !_remoteTimedOut;

    public void OnConnected(ushort channelId)
    {
        lock (_gate)
        {
            _channelId = channelId;
            _isConnected = true;
            _monitorReady = false;
            _capsReceived = false;
            _useLongFormatNames = false;
            _canLock = false;
            _streamFileClipEnabled = false;
            _peerSupportsHugeFiles = false;
            _waitingListAck = false;
            _sentFileAck = null;
            _expiredListReplies = 0;
            _queuedFileDeadline = 0;
            _announceAgain = false;
            _remoteInFlight = false;
            _remoteTimedOut = false;
            _inFlightRequest = default;
            _queuedRemoteRequests.Clear();
            _activeRemoteLock = null;
            _remoteLocks.Clear();
            ResetStagedSnapshotLocked();
        }
    }

    public void OnDisconnected()
    {
        List<TaskCompletionSource<byte[]>> cancelledStreams = [];
        TaskCompletionSource<bool>? fileAck = null;
        bool signal = false;

        lock (_gate)
        {
            _isConnected = false;
            _connectionGeneration++;
            _lockedFiles.Clear();
            _advertisedFiles = null;
            _localFgdBytes = null;
            _localFiles = null;
            _localFileCallback = null;
            _monitorReady = false;
            _channelId = 0;
            _waitingListAck = false;
            _sentFileAck = null;
            _expiredListReplies = 0;
            _queuedFileDeadline = 0;
            _announceAgain = false;
            _remoteInFlight = false;
            _remoteTimedOut = false;
            _inFlightRequest = default;
            _queuedRemoteRequests.Clear();
            ResetStagedSnapshotLocked();

            _localFilesActive = false;
            _localFilesAcked = false;
            fileAck = _pendingFileAnnounceAck;
            _pendingFileAnnounceAck = null;

            foreach (PendingRemoteFileOperation op in _pendingRemoteStreams.Values)
                cancelledStreams.Add(op.Tcs);
            _pendingRemoteStreams.Clear();
            _activeRemoteLock = null;
            _remoteLocks.Clear();
            _remoteFiles = null;

            signal = UpdateAvailabilityEventLocked();
        }

        fileAck?.TrySetResult(false);
        foreach (TaskCompletionSource<byte[]> tcs in cancelledStreams)
            tcs.TrySetException(new HvRdpProtocolException(HvRdpErrorCode.Cancelled, "Clipboard channel disconnected."));

        if (signal)
            _signalDispatcher();
    }

    public void OnDataReceived(ReadOnlySpan<byte> completePdu)
    {
        if (completePdu.Length < 8)
            throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Truncated CLIPRDR_HEADER.");

        ushort msgType = BinaryPrimitives.ReadUInt16LittleEndian(completePdu[0..2]);
        ushort msgFlags = BinaryPrimitives.ReadUInt16LittleEndian(completePdu[2..4]);
        uint dataLen = BinaryPrimitives.ReadUInt32LittleEndian(completePdu[4..8]);
        ReadOnlySpan<byte> body = completePdu[8..];

        bool isFailedResponse = (msgFlags & CbResponseFail) != 0 &&
            msgType is CbFormatListResponse or CbFormatDataResponse or CbFileContentsResponse;

        if (!isFailedResponse)
        {
            if (dataLen > (uint)body.Length)
                throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, $"CLIPRDR PDU 0x{msgType:X4} declared dataLen={dataLen} > available={body.Length}.");
            body = body[..(int)dataLen];
        }
        else if (dataLen <= (uint)body.Length)
        {
            body = body[..(int)dataLen];
        }

        switch (msgType)
        {
            case CbClipCaps:
                HandleClipCaps(body);
                break;

            case CbMonitorReady:
                HandleMonitorReady((ulong)Environment.TickCount64);
                break;

            case CbFormatList:
                HandleServerFormatList(msgFlags, body, (ulong)Environment.TickCount64);
                break;

            case CbFormatListResponse:
                HandleServerFormatListResponse(msgFlags, (ulong)Environment.TickCount64);
                break;

            case CbFormatDataRequest:
                HandleServerFormatDataRequest(body);
                break;

            case CbFormatDataResponse:
                HandleServerFormatDataResponse(msgFlags, body, (ulong)Environment.TickCount64);
                break;

            case CbFileContentsRequest:
                HandleServerFileContentsRequest(body);
                break;

            case CbFileContentsResponse:
                HandleServerFileContentsResponse(msgFlags, body);
                break;

            case CbLockClipData:
            case CbUnlockClipData:
                if (body.Length != 4) break;
                uint id = BinaryPrimitives.ReadUInt32LittleEndian(body);
                lock (_gate)
                {
                    if (msgType == CbUnlockClipData)
                        _lockedFiles.Remove(id);
                    else if (IsAvailableLocked && _canLock && _streamFileClipEnabled &&
                        _advertisedFiles is { } selected && _lockedFiles.Count < 16)
                        _lockedFiles.TryAdd(id, selected);
                }
                break;

            case CbTempDirectory:
                // Optional PDUs ignored cleanly without tearing down the session.
                break;
        }
    }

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

        lock (_gate)
        {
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
                _staticMux.SendChannelPdu(chId, unlockPdu);
            if (pduToSend is not null)
                _staticMux.SendChannelPdu(chId, pduToSend);
        }

        _signalDispatcher();
        return true;
    }


    public int CheckTimeoutsAndGetWaitMs(ulong nowTickMs)
    {
        byte[]? unWedgedListPdu = null;
        TaskCompletionSource<bool>? expired = null;
        ushort chId = 0;
        bool signal = false;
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
                    signal = UpdateAvailabilityEventLocked();
                }
                else
                {
                    int remWait = Math.Max(1, (int)(RemoteRequestTimeoutMs - elapsed));
                    waitMs = waitMs == Timeout.Infinite ? remWait : Math.Min(waitMs, remWait);
                }
            }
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
                    HvRdpSession.RaiseEventSafely(AvailabilityChanged, evt.Available);
                    break;
                case PendingUiEventKind.Clipboard:
                    if (evt.Snapshot is not null)
                        HvRdpSession.RaiseEventSafely(ClipboardReceived, evt.Snapshot);
                    break;
                case PendingUiEventKind.Reset:
                    HvRdpSession.RaiseEventSafely(RemoteClipboardReset, evt.Epoch);
                    break;
                case PendingUiEventKind.Files:
                    HvRdpSession.RaiseEventSafely(FilesReceived, evt.RemoteFiles);
                    break;
            }
        }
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

            foreach (var format in Formats)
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
            foreach (var format in Formats)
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
            return true;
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

        return true;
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

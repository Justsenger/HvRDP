using System.Buffers;
using System.Buffers.Binary;
using System.Text;
using HvRDP.Protocol;

namespace HvRDP.Channels;

/// <summary>
/// Hardened <c>MS-RDPECLIP</c> (<c>cliprdr</c>) static virtual channel implementing <see cref="IHvRdpClipboardEndpoint"/>.
/// Features:
/// <list type="bullet">
/// <item>Immediate 0-format <c>CB_FORMAT_LIST</c> upon <c>CB_MONITOR_READY</c> so Guest→Host works on the first <c>Ctrl+C</c> without prior Host→Guest writes.</item>
/// <item>3s <c>waitingListAck</c> un-wedge &amp; burst coalescing; 30s no-ID <c>CB_FORMAT_DATA_REQUEST</c> quarantine preventing off-by-one format misattribution.</item>
/// <item>Bidirectional <c>CF_UNICODETEXT</c>, <c>CF_DIB</c>, <c>HTML Format</c>, and 64-bit streaming <c>FileGroupDescriptorW</c> + <c>FileContents</c> (<c>SIZE</c> &amp; <c>RANGE</c>).</item>
/// <item>Strict relative path sanitizer blocking traversal (<c>..</c>), absolute roots, drive/ADS colons (<c>:</c>), control chars, and Win32 reserved device names.</item>
/// </list>
/// </summary>
internal sealed class CliprdrChannel : IStaticChannelHandler, IHvRdpClipboardEndpoint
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

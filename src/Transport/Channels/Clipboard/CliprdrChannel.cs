using System.Buffers.Binary;
using HvRDP.Protocol;

namespace HvRDP.Channels;

/// <summary>
/// (<c>cliprdr</c>) static virtual channel implementing <see cref="IHvRdpClipboardEndpoint"/>.
/// <list type="bullet">
/// <item>Sends an empty <c>CB_FORMAT_LIST</c> on <c>CB_MONITOR_READY</c> so the first copy
/// from the virtual machine works before the host writes to the clipboard.</item>
/// <item>Coalesces updates while awaiting a list acknowledgement for up to three seconds.
/// A 30-second quarantine prevents a late, untagged <c>CB_FORMAT_DATA_REQUEST</c> response
/// from being attributed to the next format.</item>
/// <item>Transfers <c>CF_UNICODETEXT</c>, <c>CF_DIB</c>, <c>HTML Format</c>, and 64-bit
/// file streams using <c>FileGroupDescriptorW</c> and <c>FileContents</c> (size and range).</item>
/// <item>Rejects traversal, absolute roots, drive or stream colons, control characters,
/// and reserved Win32 device names in relative paths.</item>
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

    private sealed class PendingRemoteFileOperation(uint epoch, uint flags, uint lockId, int limit, long? declaredSize, TaskCompletionSource<byte[]> tcs)
    {
        public uint Epoch { get; } = epoch;
        public uint LockId { get; } = lockId;
        public bool Locked => LockId != 0;
        public int Limit { get; } = limit;
        public long? DeclaredSize { get; } = declaredSize;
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
    private StaticChannelMux _staticMux;
    private CancellationToken _connectionToken;

    internal void Bind(StaticChannelMux mux, CancellationToken token)
    {
        lock (_gate)
        {
            _staticMux = mux;
            _connectionToken = token;
        }
    }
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
    private static readonly (uint Id, string? Name, RemoteRequestTarget Target)[] s_formats =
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
    private readonly Action? _onMonitorReady;
    private readonly IHvRdpDiagnosticSink? _diagnostics;

    public CliprdrChannel(
        StaticChannelMux staticMux,
        Action signalDispatcher,
        Func<bool> injectPasteCtrlV,
        bool initialEnableRemoteFileLists = false,
        Action? onMonitorReady = null,
        IHvRdpDiagnosticSink? diagnostics = null)
    {
        _staticMux = staticMux;
        _signalDispatcher = signalDispatcher;
        _injectPasteCtrlV = injectPasteCtrlV;
        _enableRemoteFileLists = initialEnableRemoteFileLists ? 1 : 0;
        _onMonitorReady = onMonitorReady;
        _diagnostics = diagnostics;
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
}

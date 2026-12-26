using System.Buffers.Binary;
using HvRDP.Graphics;

namespace HvRDP.Channels;

/// <summary>
/// Dynamic Display Control channel (<c>Microsoft::Windows::RDS::DisplayControl</c>).
/// Enforces even-aligned widths (<c>width &amp; ~1</c> for H.264/HEVC 4:2:0 compatibility),
/// physical mm estimation from DPI (<c>[10..10000]</c> mm), <c>DesktopScaleFactor</c> (<c>[100..500]</c>),
/// <c>DeviceScaleFactor</c> (<c>100/140/180</c>), and <c>200 ms</c> coalescing debounce so rapid drag-resizes
/// are never dropped by Windows RDS server-side rate limiting.
/// </summary>
internal sealed class DispChannel : ISingleInstanceChannel, IDynamicChannelInstance
{
    public const string DvcChannelName = "Microsoft::Windows::RDS::DisplayControl";

    public const uint PduTypeCaps = 0x00000005u;
    public const uint PduTypeMonitorLayout = 0x00000002u;
    public const uint MonitorPrimary = 0x00000001u;
    public const uint MonitorLayoutEntryBytes = 40u;

    private const uint ErrorNotReady = 0x00000015u;       // ERROR_NOT_READY
    private const uint ErrorInvalidParameter = 0x00000057u; // ERROR_INVALID_PARAMETER
    private const ulong UnconfirmedReplayDelayMs = 600;

    private readonly object _gate = new();
    private readonly Action _signalDispatcher;
    private readonly Action<uint>? _onResizeRejected;
    private readonly Queue<uint> _pendingRejections = new(2);

    private readonly Func<(uint Version, bool ActiveHevc, bool Fallback2k)>? _graphicsMode;

    private Action<ReadOnlySpan<byte>>? _sendCallback;
    private bool _isOpen, _capsReceived, _invalidCaps, _hasSentOnce, _targetSent;
    private uint _maxNumMonitors, _maxAreaFactorA, _maxAreaFactorB;
    private ulong _lastSendTickMs, _bindGen, _emitGen, _maxCompletedGen;
    private enum Pending { None, Normal, NotReady }
    private Pending _pending;
    private bool _replayed, _resetReplayed, _monitorReadyReplayed, _unconfirmedReplayed, _newBindingReady;
    private bool _loggedIn, _desktopFrame, _implicitLayout;
    private uint _lastScale, _confirmedScale;
    private (int Width, int Height, uint Scale)? _target;
    private (int Width, int Height)? _lastSent, _lastResetSize, _confirmedSize;

    internal bool HasImplicitTarget { get { lock (_gate) return _implicitLayout; } }

    internal ((int Width, int Height, uint Scale)? Target, (int Width, int Height)? LastSent) GetDesktopState()
    {
        lock (_gate)
            return (_target, _lastSent);
    }

    internal void PrepareReconnect(int width, int height, uint scale)
    {
        lock (_gate)
        {
            _pendingRejections.Clear();
            _target = (width, height, scale);
            _lastSent = _lastResetSize = _confirmedSize = null;
            _confirmedScale = 0;
            _pending = Pending.Normal;
            // The fitted activation size need not be the user's original request.
            _implicitLayout = true;
            _loggedIn = _desktopFrame = _replayed = _resetReplayed = _monitorReadyReplayed = _unconfirmedReplayed = _newBindingReady = false;
            _isOpen = _capsReceived = _hasSentOnce = _targetSent = _invalidCaps = false;
            _sendCallback = null;
            _lastSendTickMs = _emitGen = _maxCompletedGen = 0;
            _bindGen++;
            _maxNumMonitors = _maxAreaFactorA = _maxAreaFactorB = 0;
        }
    }

    public DispChannel(Action signalDispatcher, Action<uint>? onResizeRejected = null,
        Func<(uint Version, bool ActiveHevc, bool Fallback2k)>? graphicsMode = null)
    {
        _signalDispatcher = signalDispatcher;
        _onResizeRejected = onResizeRejected;
        _graphicsMode = graphicsMode;
    }

    public string ChannelName => DvcChannelName;

    public bool IsReady { get { lock (_gate) return _isOpen && _capsReceived; } }

    public IDynamicChannelInstance? AcceptChannel(uint dynamicChannelId, Action<ReadOnlySpan<byte>> sendCallback)
    {
        _ = dynamicChannelId;
        lock (_gate)
        {
            _sendCallback = sendCallback;
            _newBindingReady = _invalidCaps = _hasSentOnce = _isOpen = _capsReceived = false;
            _emitGen = _maxCompletedGen = 0;
            _bindGen++;
        }
        return this;
    }

    public void OnOpen() { lock (_gate) _isOpen = true; }

    public void OnClose()
    {
        bool hadPending = false;
        lock (_gate)
        {
            _isOpen = false;
            _hasSentOnce = _invalidCaps = _capsReceived = false;
            _sendCallback = null;
            if (_pending == Pending.Normal)
            {
                RejectLocked(ErrorNotReady);
                hadPending = true;
            }
        }

        if (hadPending)
            _signalDispatcher();
    }

    public void OnDataReceived(ReadOnlySpan<byte> completePdu)
    {
        if (completePdu.Length < 8)
            throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Truncated DISPLAY_CONTROL_HEADER.");

        uint pduType = BinaryPrimitives.ReadUInt32LittleEndian(completePdu[0..4]);
        uint pduLen = BinaryPrimitives.ReadUInt32LittleEndian(completePdu[4..8]);
        if (pduLen < 8 || pduLen > (uint)completePdu.Length)
            throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, $"Malformed DISPLAY_CONTROL_HEADER length {pduLen} (avail={completePdu.Length}).");

        if (pduType != PduTypeCaps)
            return;

        if (pduLen < 20)
            throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Truncated DISPLAY_CONTROL_CAPS_PDU.");

        uint maxMon = BinaryPrimitives.ReadUInt32LittleEndian(completePdu[8..12]);
        uint factorA = BinaryPrimitives.ReadUInt32LittleEndian(completePdu[12..16]);
        uint factorB = BinaryPrimitives.ReadUInt32LittleEndian(completePdu[16..20]);

        lock (_gate)
        {
            bool wasReady = _capsReceived;
            _maxNumMonitors = maxMon;
            _maxAreaFactorA = factorA;
            _maxAreaFactorB = factorB;
            _capsReceived = _maxNumMonitors >= 1 && factorA != 0 && factorB != 0;
            _invalidCaps = !_capsReceived;
            if (!wasReady && _capsReceived) _newBindingReady = true;
        }
        FlushOrSchedule((ulong)Environment.TickCount64);
    }

    internal void OnLoginCompleted()
    {
        lock (_gate) _loggedIn = true;
    }

    internal void OnDesktopFrame()
    {
        bool wake = false;
        lock (_gate)
        {
            if (!_loggedIn)
                return;
            if (!_desktopFrame)
            {
                _desktopFrame = true;
                if (_pending == Pending.NotReady)
                    wake = true;
            }
            if (_pending == Pending.None && !_resetReplayed &&
                _target is { } target && _lastResetSize is { } rst &&
                _lastSent is not null && _confirmedSize != FitLocked(target.Width, target.Height))
            {
                _resetReplayed = true;
                _pending = _isOpen ? Pending.Normal : Pending.NotReady;
                if (_isOpen)
                    wake = true;
            }
        }
        // A GPU frame may arrive on the graphics worker. Only wake the dispatcher here.
        if (wake)
            _signalDispatcher();
    }

    internal void OnInteractiveDesktopReady()
    {
        bool wake = false;
        lock (_gate)
        {
            _loggedIn = true;
            _desktopFrame = true;
            if (_pending == Pending.None && !_monitorReadyReplayed && _target is { } target)
            {
                var fitted = FitLocked(target.Width, target.Height);
                if (_lastSent != fitted || _lastScale != target.Scale ||
                    (_lastResetSize is not null && _confirmedSize != fitted))
                {
                    _monitorReadyReplayed = true;
                    _pending = _isOpen ? Pending.Normal : Pending.NotReady;
                    wake = _isOpen;
                }
            }
            else if (_pending == Pending.NotReady && _isOpen)
            {
                wake = true;
            }
        }
        if (wake)
            _signalDispatcher();
    }

    internal void OnGraphicsReset(int width, int height)
    {
        bool wake = false;
        lock (_gate)
        {
            _lastResetSize = (width, height);
            _confirmedSize = (width, height);
            if (_lastSent is { } sent)
            {
                if (sent == (width, height))
                {
                    _confirmedScale = _lastScale;
                }
                else if (_loggedIn && !_resetReplayed && _pending == Pending.None && _target is { } target &&
                    FitLocked(target.Width, target.Height) != (width, height))
                {
                    // A server desktop transition (e.g. Windows 11 22631+ post-logon 1024x768 surface reset)
                    // superseded our earlier layout. Schedule one post-login self-heal replay.
                    _resetReplayed = true;
                    _pending = _isOpen ? Pending.Normal : Pending.NotReady;
                    wake = _isOpen;
                }
            }
        }
        if (wake)
            _signalDispatcher();
    }

    internal void RejectResize(uint errorCode)
    {
        lock (_gate)
        {
            if (errorCode != ErrorNotReady && _lastSent is not null && !_targetSent && _target is not null)
                _pendingRejections.Enqueue(errorCode);
            else
                RejectLocked(errorCode);
        }
        _signalDispatcher();
    }

    // Record the transition before publishing the event. Late event delivery must never
    // re-arm a retry for a different request or for an already replaced DVC.
    private void RejectLocked(uint errorCode)
    {
        _pendingRejections.Enqueue(errorCode);
        _newBindingReady = false;
        if (errorCode == ErrorNotReady && _target.HasValue && !_replayed)
            _pending = Pending.NotReady;
        else
        {
            _pending = Pending.None;
            if (errorCode != ErrorNotReady)
            {
                _target = null;
                _targetSent = false;
            }
        }
    }

    // Store the intent synchronously. An older queued resize must never overwrite a newer
    // target when login, CAPS and UI input race. Only the dispatcher or DVC can emit a layout.
    internal void QueueResize(int width, int height, uint desktopScale)
    {
        if (StageResize(width, height, desktopScale)) _signalDispatcher();
    }

    public void RequestResize(int width, int height, uint desktopScale, ulong nowTickMs)
    {
        if (StageResize(width, height, desktopScale)) FlushOrSchedule(nowTickMs);
    }

    private bool StageResize(int width, int height, uint desktopScale)
    {
        int evenWidth = width & ~1;
        lock (_gate)
        {
            if (evenWidth < HvRdpLimits.MinDesktopDimension || evenWidth > HvRdpLimits.MaxSurfaceDimension ||
                height < HvRdpLimits.MinDesktopDimension || height > HvRdpLimits.MaxSurfaceDimension ||
                desktopScale < HvRdpLimits.MinDesktopScale || desktopScale > HvRdpLimits.MaxDesktopScale ||
                _invalidCaps || (_capsReceived && !IsWithinServerAreaLimitLocked(evenWidth, height)))
            {
                RejectLocked(ErrorInvalidParameter);
                return true;
            }

            var requested = (evenWidth, height, desktopScale);
            var fitted = FitLocked(evenWidth, height);
            bool targetChanged = _target != requested;
            bool confirmed = !_implicitLayout && _hasSentOnce && _lastScale == desktopScale && _lastSent == fitted &&
                (_lastResetSize is null || (_confirmedSize == fitted && _confirmedScale == desktopScale));
            if (!targetChanged && (_pending != Pending.None || confirmed))
            {
                _implicitLayout = false;
                return false;
            }
            _implicitLayout = false;
            _target = requested;
            _targetSent = false;
            _replayed = false;
            if (targetChanged)
                _resetReplayed = _monitorReadyReplayed = _unconfirmedReplayed = false;
            if (_pending != Pending.None) return false;
            if (!_isOpen) RejectLocked(ErrorNotReady);
            else _pending = Pending.Normal;
            return true;
        }
    }

    private void FlushOrSchedule(ulong now)
    {
        int wait = GetWaitTimeoutMs(now);
        lock (_gate)
            if (wait == Timeout.Infinite && _pendingRejections.Count == 0) return;
        _signalDispatcher();
    }

    public int GetWaitTimeoutMs(ulong nowTickMs)
    {
        Action<ReadOnlySpan<byte>>? sender;
        (int Width, int Height) size;
        uint scale;
        ulong bindGen, gen;
        bool armWatchdog;
        lock (_gate)
        {
            if (_pending == Pending.None && _loggedIn && _isOpen && _capsReceived && _lastSent is not null &&
                !_unconfirmedReplayed && _lastResetSize is not null && _target is { } unconfirmed)
            {
                var expected = FitLocked(unconfirmed.Width, unconfirmed.Height);
                if (_lastSent == expected && _confirmedSize != expected)
                {
                    ulong sinceSend = nowTickMs >= _lastSendTickMs ? nowTickMs - _lastSendTickMs : UnconfirmedReplayDelayMs;
                    if (sinceSend < UnconfirmedReplayDelayMs)
                        return (int)(UnconfirmedReplayDelayMs - sinceSend);
                    _unconfirmedReplayed = true;
                    _pending = Pending.Normal;
                }
            }

            if (_pending == Pending.None || _target is not { } pending || !_isOpen || _sendCallback is null)
                return Timeout.Infinite;
            if (_invalidCaps || (_capsReceived && !IsWithinServerAreaLimitLocked(pending.Width, pending.Height)))
            {
                RejectLocked(ErrorInvalidParameter);
                return Timeout.Infinite;
            }
            if (!_capsReceived || (_pending == Pending.NotReady && !_newBindingReady && !_desktopFrame))
                return Timeout.Infinite;

            ulong elapsed = _hasSentOnce && nowTickMs >= _lastSendTickMs
                ? nowTickMs - _lastSendTickMs : HvRdpLimits.DispThrottleIntervalMs;
            if (elapsed < HvRdpLimits.DispThrottleIntervalMs)
                return (int)(HvRdpLimits.DispThrottleIntervalMs - elapsed);

            size = FitLocked(pending.Width, pending.Height);
            scale = pending.Scale;
            sender = _sendCallback;
            bindGen = _bindGen;
            gen = ++_emitGen;
            _lastSent = size;
            _lastScale = scale;
            if (_lastResetSize is null || _lastResetSize == size)
            {
                _confirmedSize = size;
                _confirmedScale = scale;
            }
            armWatchdog = _loggedIn && !_unconfirmedReplayed && _lastResetSize is not null && _confirmedSize != size;
            _replayed = _pending == Pending.NotReady;
            _pending = Pending.None;
            _hasSentOnce = _targetSent = true;
            _lastSendTickMs = nowTickMs;
        }

        Span<byte> layout = stackalloc byte[56];
        WriteMonitorLayout(size.Width, size.Height, scale, layout);
        sender(layout);
        bool rewake = false;
        lock (_gate)
        {
            if (bindGen == _bindGen)
            {
                if (gen < _maxCompletedGen)
                {
                    if (_target is not null && _pending == Pending.None)
                    {
                        _pending = _isOpen ? Pending.Normal : Pending.NotReady;
                        rewake = _isOpen;
                    }
                }
                else _maxCompletedGen = gen;
            }
        }
        if (rewake) _signalDispatcher();
        return armWatchdog ? (int)UnconfirmedReplayDelayMs : Timeout.Infinite;
    }

    public void DrainPendingEventsOutsideLocks()
    {
        while (true)
        {
            uint err;
            lock (_gate)
            {
                if (_pendingRejections.Count == 0)
                    break;
                err = _pendingRejections.Dequeue();
            }

            _onResizeRejected?.Invoke(err);
        }
    }

    private (int Width, int Height) FitLocked(int width, int height)
    {
        var (version, activeHevc, fallback2k) = _graphicsMode?.Invoke() ?? default;
        return FitDesktop(version, width, height, activeHevc, fallback2k);
    }

    private const int FallbackEdge = 2560;
    private const int FallbackPixels = FallbackEdge * 1440;

    private static long AlignedPixels(int width, int height) =>
        ((width + 15L) & ~15L) * ((height + 15L) & ~15L);

    internal static bool ExceedsFallbackBudget(int width, int height) =>
        width > FallbackEdge || height > FallbackEdge || AlignedPixels(width, height) > FallbackPixels;

    internal static (int Width, int Height) FitDesktop(uint version, int width, int height, bool activeHevc, bool fallback2k = false)
    {
        // AVC accepts 4096 per axis and 0x900000 pixels inclusive. Budget for padded blocks.
        bool hevc = version >= RdpgfxCapVersions.V112 && activeHevc;
        int edge = fallback2k ? FallbackEdge : hevc ? HvRdpLimits.MaxSurfaceDimension : 4096;
        int pixels = fallback2k ? FallbackPixels : hevc ? HvRdpLimits.MaxFrameBufferBytes / 4 : 4096 * 2304;
        long alignedPixels = AlignedPixels(width, height);
        if (width <= edge && height <= edge && alignedPixels <= pixels)
            return (width, height);

        double factor = Math.Min((double)edge / Math.Max(width, height), Math.Sqrt((double)pixels / alignedPixels));
        static int Fit(int value, double ratio) =>
            Math.Max(HvRdpLimits.MinDesktopDimension, (int)(value * ratio) & ~15);
        return (Fit(width, factor), Fit(height, factor));
    }

    public static byte[] BuildMonitorLayoutPdu(int width, int height, uint desktopScale)
    {
        byte[] pdu = new byte[56];
        WriteMonitorLayout(width, height, desktopScale, pdu);
        return pdu;
    }

    private static void WriteMonitorLayout(int width, int height, uint desktopScale, Span<byte> s)
    {
        int evenWidth = Math.Clamp(width & ~1, HvRdpLimits.MinDesktopDimension, HvRdpLimits.MaxSurfaceDimension);
        int clampedHeight = Math.Clamp(height, HvRdpLimits.MinDesktopDimension, HvRdpLimits.MaxSurfaceDimension);
        uint clampedScale = Math.Clamp(desktopScale, HvRdpLimits.MinDesktopScale, HvRdpLimits.MaxDesktopScale);
        const uint deviceScale = 100u; // Windows 10/11 desktop DPI scaling rules
        uint physWidthMm = (uint)Math.Clamp((long)((ulong)evenWidth * 2540UL / (96UL * clampedScale)), 10L, 10000L);
        uint physHeightMm = (uint)Math.Clamp((long)((ulong)clampedHeight * 2540UL / (96UL * clampedScale)), 10L, 10000L);
        // DISPLAY_CONTROL_HEADER (8 bytes) + MONITOR_LAYOUT_PDU header (8 bytes) + MONITOR_LAYOUT (40 bytes)
        BinaryPrimitives.WriteUInt32LittleEndian(s[0..4], PduTypeMonitorLayout);
        BinaryPrimitives.WriteUInt32LittleEndian(s[4..8], 56u);
        BinaryPrimitives.WriteUInt32LittleEndian(s[8..12], MonitorLayoutEntryBytes);
        BinaryPrimitives.WriteUInt32LittleEndian(s[12..16], 1u);
        BinaryPrimitives.WriteUInt32LittleEndian(s[16..20], MonitorPrimary);
        BinaryPrimitives.WriteInt32LittleEndian(s[20..24], 0);
        BinaryPrimitives.WriteInt32LittleEndian(s[24..28], 0);
        BinaryPrimitives.WriteUInt32LittleEndian(s[28..32], (uint)evenWidth);
        BinaryPrimitives.WriteUInt32LittleEndian(s[32..36], (uint)clampedHeight);
        BinaryPrimitives.WriteUInt32LittleEndian(s[36..40], physWidthMm);
        BinaryPrimitives.WriteUInt32LittleEndian(s[40..44], physHeightMm);
        BinaryPrimitives.WriteUInt32LittleEndian(s[44..48], 0u);
        BinaryPrimitives.WriteUInt32LittleEndian(s[48..52], clampedScale);
        BinaryPrimitives.WriteUInt32LittleEndian(s[52..56], deviceScale);
    }

    private bool IsWithinServerAreaLimitLocked(int width, int height)
    {
        if (_graphicsMode?.Invoke().Fallback2k == true)
            (width, height) = FitDesktop(0, width, height, false, fallback2k: true);

        // Compare by division to avoid overflowing the three-factor DISP area limit.
        ulong area = (ulong)width * (ulong)height;
        return _maxNumMonitors != 0 &&
            (area + _maxNumMonitors - 1) / _maxNumMonitors <= (ulong)_maxAreaFactorA * _maxAreaFactorB;
    }
}

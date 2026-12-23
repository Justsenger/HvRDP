using System.Buffers.Binary;
using HvRDP.Protocol;
using HvRDP.Graphics.D3D11;

namespace HvRDP.Channels;

/// <summary>
/// Dynamic Display Control channel (<c>MS-RDPEDISP</c>, <c>Microsoft::Windows::RDS::DisplayControl</c>).
/// Enforces even-aligned widths (<c>width &amp; ~1</c> for H.264/HEVC 4:2:0 compatibility),
/// physical mm estimation from DPI (<c>[10..10000]</c> mm), <c>DesktopScaleFactor</c> (<c>[100..500]</c>),
/// <c>DeviceScaleFactor</c> (<c>100/140/180</c>), and <c>200 ms</c> coalescing debounce so rapid drag-resizes
/// are never dropped by Windows RDS server-side rate limiting.
/// </summary>
internal sealed class DispChannel : IDynamicChannelListener, IDynamicChannelInstance
{
    public const string DvcChannelName = "Microsoft::Windows::RDS::DisplayControl";

    public const uint PduTypeCaps = 0x00000005u;
    public const uint PduTypeMonitorLayout = 0x00000002u;
    public const uint MonitorPrimary = 0x00000001u;
    public const uint MonitorLayoutEntryBytes = 40u;

    private const uint ErrorNotReady = 0x00000015u;       // ERROR_NOT_READY
    private const uint ErrorInvalidParameter = 0x00000057u; // ERROR_INVALID_PARAMETER

    private readonly object _gate = new();
    private readonly Action _signalDispatcher;
    private readonly Action<uint>? _onResizeRejected;

    private readonly Func<(uint Version, bool ActiveHevc, bool Fallback2k)>? _graphicsMode;

    private Action<ReadOnlySpan<byte>>? _sendCallback;
    private bool _isOpen;
    private bool _capsReceived;
    private bool _invalidCaps;
    private uint _maxNumMonitors;
    private uint _maxAreaFactorA;
    private uint _maxAreaFactorB;

    private bool _hasSentOnce;
    private ulong _lastSendTickMs;
    private bool _hasPendingResize;
    private (int Width, int Height, uint Scale)? _target;
    private (int Width, int Height)? _lastSent;

    internal ((int Width, int Height, uint Scale)? Target, (int Width, int Height)? LastSent) GetDesktopState()
    {
        lock (_gate)
            return (_target, _lastSent);
    }

    internal bool TryUpdateReconnectTarget(int width, int height, uint scale)
    {
        lock (_gate)
        {
            if (!_hasPendingResize || _capsReceived || _invalidCaps)
                return false;
            _target = (width, height, scale);
            return true;
        }
    }

    internal void PrepareReconnect(int width, int height, uint scale)
    {
        lock (_gate)
        {
            _pendingRejections.Clear();
            _target = (width, height, scale);
            _lastSent = null;
            _hasPendingResize = true;
            _hasSentOnce = _invalidCaps = false;
            _lastSendTickMs = 0;
            _maxNumMonitors = _maxAreaFactorA = _maxAreaFactorB = 0;
        }
    }
    private readonly Queue<uint> _pendingRejections = new(2);

    public DispChannel(Action signalDispatcher, Action<uint>? onResizeRejected = null,
        Func<(uint Version, bool ActiveHevc, bool Fallback2k)>? graphicsMode = null)
    {
        _signalDispatcher = signalDispatcher;
        _onResizeRejected = onResizeRejected;
        _graphicsMode = graphicsMode;
    }

    public string ChannelName => DvcChannelName;

    public bool IsReady
    {
        get
        {
            lock (_gate)
                return _isOpen && _capsReceived;
        }
    }

    public IDynamicChannelInstance? AcceptChannel(uint dynamicChannelId, Action<ReadOnlySpan<byte>> sendCallback)
    {
        _ = dynamicChannelId;
        lock (_gate)
        {
            _sendCallback = sendCallback;
            _invalidCaps = false;
            _hasSentOnce = false;
            _isOpen = false;
            _capsReceived = false;
        }
        return this;
    }

    public void OnOpen()
    {
        lock (_gate)
        {
            _isOpen = true;
        }
    }

    public void OnClose()
    {
        bool hadPending = false;
        lock (_gate)
        {
            _isOpen = false;
            _capsReceived = false;
            _sendCallback = null;
            if (_hasPendingResize)
            {
                _hasPendingResize = false;
                _pendingRejections.Enqueue(ErrorNotReady);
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

        byte[]? immediateLayout = null;
        Action<ReadOnlySpan<byte>>? sender = null;
        bool rejected = false;

        lock (_gate)
        {
            _maxNumMonitors = maxMon;
            _maxAreaFactorA = factorA;
            _maxAreaFactorB = factorB;
            _capsReceived = _maxNumMonitors >= 1 && factorA != 0 && factorB != 0;
            _invalidCaps = !_capsReceived;

            if (_hasPendingResize && _target is { } pending)
            {
                if (!_capsReceived || !IsWithinServerAreaLimitLocked(pending.Width, pending.Height))
                {
                    _hasPendingResize = false;
                    _pendingRejections.Enqueue(ErrorInvalidParameter);
                    rejected = true;
                }
                else if (_isOpen && _sendCallback is not null)
                {
                    ulong now = (ulong)Environment.TickCount64;
                    if (!_hasSentOnce || now - _lastSendTickMs >= HvRdpLimits.DispThrottleIntervalMs)
                    {
                        immediateLayout = BuildSafeLayoutLocked(pending.Width, pending.Height, pending.Scale);
                        sender = _sendCallback;
                        _hasPendingResize = false;
                        _hasSentOnce = true;
                        _lastSendTickMs = now;
                    }
                }
            }
        }

        if (immediateLayout is not null && sender is not null)
            sender(immediateLayout);

        if (rejected || _hasPendingResize)
            _signalDispatcher();
    }

    public void RequestResize(int width, int height, uint desktopScale, ulong nowTickMs)
    {
        int evenWidth = width & ~1;
        if (evenWidth < HvRdpLimits.MinDesktopDimension || evenWidth > HvRdpLimits.MaxSurfaceDimension ||
            height < HvRdpLimits.MinDesktopDimension || height > HvRdpLimits.MaxSurfaceDimension ||
            desktopScale < HvRdpLimits.MinDesktopScale || desktopScale > HvRdpLimits.MaxDesktopScale)
        {
            EnqueueRejection(ErrorInvalidParameter);
            return;
        }

        byte[]? layoutToSend = null;
        Action<ReadOnlySpan<byte>>? sender = null;
        bool scheduleTimer = false;
        bool rejected = false;

        lock (_gate)
        {
            if (!_isOpen && !_hasPendingResize)
            {
                // Keep the latest intent even if the first connection is still at LogonUI.
                _target = (evenWidth, height, desktopScale);
                _pendingRejections.Enqueue(ErrorNotReady);
                rejected = true;
            }
            else if (_invalidCaps || (_capsReceived && !IsWithinServerAreaLimitLocked(evenWidth, height)))
            {
                _pendingRejections.Enqueue(ErrorInvalidParameter);
                rejected = true;
            }
            else
            {
                _target = (evenWidth, height, desktopScale);
                if (_capsReceived && (!_hasSentOnce || nowTickMs - _lastSendTickMs >= HvRdpLimits.DispThrottleIntervalMs))
                {
                    layoutToSend = BuildSafeLayoutLocked(evenWidth, height, desktopScale);
                    sender = _sendCallback;
                    _hasPendingResize = false;
                    _hasSentOnce = true;
                    _lastSendTickMs = nowTickMs;
                }
                else
                {
                    _hasPendingResize = true;
                    scheduleTimer = _capsReceived;
                }
            }
        }

        if (layoutToSend is not null && sender is not null)
            sender(layoutToSend);

        if (scheduleTimer || rejected)
            _signalDispatcher();
    }

    public int GetWaitTimeoutMs(ulong nowTickMs)
    {
        byte[]? dueLayout = null;
        Action<ReadOnlySpan<byte>>? sender = null;
        int waitMs = Timeout.Infinite;

        lock (_gate)
        {
            if (_hasPendingResize && _target is { } pending && _isOpen && _capsReceived && _sendCallback is not null)
            {
                ulong elapsed = _hasSentOnce && nowTickMs >= _lastSendTickMs ? nowTickMs - _lastSendTickMs : HvRdpLimits.DispThrottleIntervalMs;
                if (elapsed >= HvRdpLimits.DispThrottleIntervalMs)
                {
                    dueLayout = BuildSafeLayoutLocked(pending.Width, pending.Height, pending.Scale);
                    sender = _sendCallback;
                    _hasPendingResize = false;
                    _hasSentOnce = true;
                    _lastSendTickMs = nowTickMs;
                }
                else
                {
                    waitMs = Math.Max(1, (int)(HvRdpLimits.DispThrottleIntervalMs - elapsed));
                }
            }
        }

        if (dueLayout is not null && sender is not null)
            sender(dueLayout);

        return waitMs;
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

    private byte[] BuildSafeLayoutLocked(int width, int height, uint scale)
    {
        // Re-evaluate at send time. Negotiation may have changed during coalescing.
        var (version, activeHevc, fallback2k) = _graphicsMode?.Invoke() ?? default;
        var size = FitDesktop(version, width, height, activeHevc, fallback2k);
        _lastSent = size;
        return BuildMonitorLayoutPdu(size.Width, size.Height, scale);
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
        int evenWidth = Math.Clamp(width & ~1, HvRdpLimits.MinDesktopDimension, HvRdpLimits.MaxSurfaceDimension);
        int clampedHeight = Math.Clamp(height, HvRdpLimits.MinDesktopDimension, HvRdpLimits.MaxSurfaceDimension);
        uint clampedScale = Math.Clamp(desktopScale, HvRdpLimits.MinDesktopScale, HvRdpLimits.MaxDesktopScale);
        const uint deviceScale = 100u; // Per console.c & Windows 10/11 MS-RDPEDISP desktop DPI scaling rules

        uint physWidthMm = (uint)Math.Clamp((long)((ulong)evenWidth * 2540UL / (96UL * clampedScale)), 10L, 10000L);
        uint physHeightMm = (uint)Math.Clamp((long)((ulong)clampedHeight * 2540UL / (96UL * clampedScale)), 10L, 10000L);

        byte[] pdu = new byte[56];
        Span<byte> s = pdu;

        // DISPLAY_CONTROL_HEADER (8 bytes): Type (4), Length (4)
        BinaryPrimitives.WriteUInt32LittleEndian(s[0..4], PduTypeMonitorLayout);
        BinaryPrimitives.WriteUInt32LittleEndian(s[4..8], 56u);

        // DISPLAY_CONTROL_MONITOR_LAYOUT_PDU header: MonitorLayoutSize = 40 (4), NumMonitors = 1 (4)
        BinaryPrimitives.WriteUInt32LittleEndian(s[8..12], MonitorLayoutEntryBytes);
        BinaryPrimitives.WriteUInt32LittleEndian(s[12..16], 1u);

        // DISPLAY_CONTROL_MONITOR_LAYOUT (40 bytes)
        BinaryPrimitives.WriteUInt32LittleEndian(s[16..20], MonitorPrimary);
        BinaryPrimitives.WriteInt32LittleEndian(s[20..24], 0); // Left
        BinaryPrimitives.WriteInt32LittleEndian(s[24..28], 0); // Top
        BinaryPrimitives.WriteUInt32LittleEndian(s[28..32], (uint)evenWidth);
        BinaryPrimitives.WriteUInt32LittleEndian(s[32..36], (uint)clampedHeight);
        BinaryPrimitives.WriteUInt32LittleEndian(s[36..40], physWidthMm);
        BinaryPrimitives.WriteUInt32LittleEndian(s[40..44], physHeightMm);
        BinaryPrimitives.WriteUInt32LittleEndian(s[44..48], 0u); // ORIENTATION_LANDSCAPE
        BinaryPrimitives.WriteUInt32LittleEndian(s[48..52], clampedScale);
        BinaryPrimitives.WriteUInt32LittleEndian(s[52..56], deviceScale);

        return pdu;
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

    private void EnqueueRejection(uint errorCode)
    {
        lock (_gate)
        {
            _pendingRejections.Enqueue(errorCode);
        }
        _signalDispatcher();
    }
}

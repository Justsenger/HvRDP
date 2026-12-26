using HvRDP.Graphics;
using HvRDP.Memory;

namespace HvRDP;

/// <summary>
/// Manages a local Hyper-V VMMS RDP console session for either basic frame-buffer mode or enhanced VMBus mode.
/// All public events are raised outside internal synchronization locks.
/// </summary>
public sealed partial class HvRdpSession : IAsyncDisposable
{
    private readonly HvRdpSessionOptions _options;
    private readonly FrameCompositor _compositor;
    private readonly BoundedInputQueue _inputQueue;
    private readonly InputSinkImpl _inputSink;
    private readonly CancellationTokenSource _stopCts = new();
    private Task? _sessionTask;
    private readonly object _lifetimeGate = new();
    private TaskCompletionSource? _cleanup;
    private int _disposed;
    private int _connected;
    private int _displayReady;
    private int _desktopWidth;
    private int _desktopHeight;
    private int _inputFlags;
    private uint _negotiatedGfxVersion;
    private uint _observedGfxCodecMask;
    private int _requiresLocalDesktopScale;
    private uint _detectedBandwidthKbps;
    private uint _detectedAverageRttMs;
    private uint _detectedBaseRttMs;

    /// <summary>Initializes a new console session with validated <paramref name="options"/>.</summary>
    public HvRdpSession(HvRdpSessionOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        _connectionOptions = _options = options;
        _quality = (int)options.Quality;
        _classicWidth = _desktopWidth = options.Width;
        _classicHeight = _desktopHeight = options.Height;
        _compositor = new FrameCompositor(options.NativeCursorMode);
        _inputQueue = new BoundedInputQueue();
        _inputSink = new InputSinkImpl(this);
        InitializeEndpointsCore();
    }

    /// <summary>Fires once session activation completes.</summary>
    public event Action<HvRdpConnectedInfo>? Connected;
    /// <summary>Fires when the virtual machine reports interactive desktop logon completion.</summary>
    public event Action? LoginCompleted;
    /// <summary>Fires once when the session terminates.</summary>
    public event Action<HvRdpDisconnectInfo>? Disconnected;
    /// <summary>Fires when a new CPU desktop frame is committed.</summary>
    public event Action<HvRdpFrame>? FrameReceived;
    /// <summary>Fires when the pointer cursor image or visibility changes in native cursor mode.</summary>
    public event Action<HvRdpCursorUpdate>? CursorChanged;
    /// <summary>Fires when a dynamic display resize request is rejected by the virtual machine.</summary>
    public event Action<uint>? ResizeRejected;
    /// <summary>Fires when local desktop scaling requirements change.</summary>
    public event Action? DesktopScaleModeChanged;
    /// <summary>Fires when an enhanced <c>rdpgfx</c> capability version is confirmed by the virtual machine.</summary>
    public event Action<uint>? GfxCapsConfirmed;

    /// <summary>Keyboard, pointer, and display resize sink.</summary>
    public IHvRdpInputSink Input => _inputSink;
    /// <summary>Bidirectional clipboard endpoint in enhanced mode, or <see langword="null"/> when disabled.</summary>
    public IHvRdpClipboardEndpoint? Clipboard => _clipboardEndpoint;
    /// <summary>Audio playback endpoint in enhanced mode, or <see langword="null"/> when disabled.</summary>
    public IHvRdpAudioOutputEndpoint? AudioOutput => _audioOutputEndpoint;
    /// <summary>Audio recording endpoint in enhanced mode, or <see langword="null"/> when disabled.</summary>
    public IHvRdpAudioInputEndpoint? AudioInput => _audioInputEndpoint;

    private int _quality;
    private readonly object _qualityGate = new();
    private int _rehandshake;
    private int _pointerActivity;
    private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Most recently accepted preference. The server chooses the actual codecs.</summary>
    public HvRdpQualityMode QualityMode => (HvRdpQualityMode)Volatile.Read(ref _quality);

    /// <summary>Updates the preferred enhanced graphics quality mode and renegotiates graphics capabilities.</summary>
    public bool SetQualityMode(HvRdpQualityMode quality)
    {
        if (!_options.EnhancedMode || !Enum.IsDefined(quality)) return false;
        lock (_qualityGate)
        {
            if (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _connected) == 0) return false;
            if (quality == QualityMode) return true;
            if (!_inputQueue.TryEnqueue(new() { Kind = OutboundCommandKind.ChangeQuality })) return false;
            Volatile.Write(ref _quality, (int)quality);
            return true;
        }
    }

    /// <summary>Confirmed <c>rdpgfx</c> capability version, or <c>0</c> when graphics pipeline extension is inactive.</summary>
    public uint NegotiatedGfxVersion => Volatile.Read(ref _negotiatedGfxVersion);
    /// <summary>Bitmask of graphics codecs observed during the session.</summary>
    public uint ObservedGfxCodecMask => Volatile.Read(ref _observedGfxCodecMask);
    /// <summary>Indicates whether the caller must scale desktop coordinates locally.</summary>
    public bool RequiresLocalDesktopScale => Volatile.Read(ref _requiresLocalDesktopScale) != 0;
    /// <summary>Most recent auto-detected network bandwidth estimate in Kbps.</summary>
    public uint DetectedBandwidthKbps => Volatile.Read(ref _detectedBandwidthKbps);
    /// <summary>Most recent auto-detected average round-trip time in milliseconds.</summary>
    public uint DetectedAverageRttMs => Volatile.Read(ref _detectedAverageRttMs);
    /// <summary>Most recent auto-detected base round-trip time in milliseconds.</summary>
    public uint DetectedBaseRttMs => Volatile.Read(ref _detectedBaseRttMs);

    private IHvRdpClipboardEndpoint? _clipboardEndpoint;
    private IHvRdpAudioOutputEndpoint? _audioOutputEndpoint;
    private IHvRdpAudioInputEndpoint? _audioInputEndpoint;

    /// <summary>Subscribes to shared Direct3D 11 GPU frame notifications in enhanced mode.</summary>
    public IDisposable SubscribeGpuFrames(Action onGpuFrameAvailable, out IHvRdpGpuFrameReader reader)
    {
        ArgumentNullException.ThrowIfNull(onGpuFrameAvailable);
        return SubscribeGpuFramesCore(onGpuFrameAvailable, out reader);
    }

    /// <summary>Captures an immutable lease to the latest desktop frame, synchronizing GPU output to CPU memory if needed.</summary>
    public HvRdpFrame? CaptureFrame()
    {
        if (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _connected) == 0)
            return null;
        SyncGpuToCpuIfNeeded();
        return _compositor.CaptureLatestFrame();
    }

    /// <summary>Begins connecting to the local Hyper-V VMMS listener in the background. May only be called once.</summary>
    public void Start() => StartCore(null);

    // In-memory protocol fixtures have no socket or externally configurable peer.
    internal void StartCore(Func<(Stream Read, Stream Write)>? testStreams)
    {
        lock (_lifetimeGate)
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            if (_sessionTask is not null)
                throw new InvalidOperationException("HvRdpSession can only be started once.");

            var token = _stopCts.Token;
            // The handshake awaits transport I/O. A dedicated thread would exit
            // at the first incomplete await and leave its handle for finalization.
            _sessionTask = Task.Run(() => RunSessionAsync(token, testStreams));
        }
    }

    /// <summary>Stops the session and releases all transport, channel, Direct3D 11, and unmanaged frame resources.</summary>
    public ValueTask DisposeAsync()
    {
        TaskCompletionSource completion;
        lock (_lifetimeGate)
        {
            if (_cleanup is not null) return new(_cleanup.Task);
            Volatile.Write(ref _disposed, 1);
            completion = _cleanup = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        _ = CompleteCleanupAsync(completion);
        return new(completion.Task);
    }

    private async Task CompleteCleanupAsync(TaskCompletionSource completion)
    {
        try
        {
            await StopAndDisposeAsync().ConfigureAwait(false);
            completion.SetResult();
        }
        catch (Exception error)
        {
            completion.SetException(error);
        }
    }

    private async Task StopAndDisposeAsync()
    {
        if (Volatile.Read(ref _pointerActivity) != 0 && Volatile.Read(ref _connected) != 0 &&
            _inputQueue.TryEnqueue(new() { Kind = OutboundCommandKind.ReleasePointers }))
        {
            try { await _released.Task.WaitAsync(TimeSpan.FromMilliseconds(150)).ConfigureAwait(false); }
            catch (TimeoutException) { }
        }
        _stopCts.Cancel();
        _inputQueue.Close();
        SignalSessionStopCore();

        if (_sessionTask is not null)
        {
            try
            {
                await _sessionTask.ConfigureAwait(false);
            }
            catch
            {
                // RunSessionAsync isolates all exceptions and reports via Disconnected.
            }
        }

        try
        {
            await DisposeRuntimeResourcesCoreAsync().ConfigureAwait(false);
        }
        finally
        {
            _compositor.Dispose();
            _inputQueue.Dispose();
            _stopCts.Dispose();
        }
    }

    partial void InitializeEndpointsCore();
    partial void SignalSessionStopCore();
    partial void SyncGpuToCpuIfNeeded();
    private partial ValueTask DisposeRuntimeResourcesCoreAsync();

    private partial IDisposable SubscribeGpuFramesCore(Action onGpuFrameAvailable, out IHvRdpGpuFrameReader reader);

    internal static void RaiseEventSafely(Action? handler)
    {
        if (handler is null)
            return;
        foreach (Action single in handler.GetInvocationList())
        {
            try { single(); }
            catch { }
        }
    }

    internal static void RaiseEventSafely<T>(Action<T>? handler, T arg)
    {
        if (handler is null)
            return;
        foreach (Action<T> single in handler.GetInvocationList())
        {
            try { single(arg); }
            catch { }
        }
    }

    internal void DeliverFrameToSubscribers(HvRdpFrame frame)
    {
        Volatile.Write(ref _desktopWidth, frame.Width);
        Volatile.Write(ref _desktopHeight, frame.Height);
        Volatile.Write(ref _displayReady, 1);

        var handlers = FrameReceived;
        if (handlers is null)
            return;

        foreach (Action<HvRdpFrame> handler in handlers.GetInvocationList())
        {
            using var borrowed = frame.Retain();
            try
            {
                handler(borrowed);
            }
            catch
            {
            }
        }
    }

    internal void AttachEndpointsInternal(
        IHvRdpClipboardEndpoint? clipboard,
        IHvRdpAudioOutputEndpoint? audioOutput,
        IHvRdpAudioInputEndpoint? audioInput)
    {
        _clipboardEndpoint = clipboard;
        _audioOutputEndpoint = audioOutput;
        _audioInputEndpoint = audioInput;
    }

    internal void OnConnectedInternal(HvRdpConnectedInfo info)
    {
        if (Interlocked.Exchange(ref _connected, 1) == 0)
            RaiseEventSafely(Connected, info);
    }

    internal void OnLoginCompletedInternal()
    {
        if (Volatile.Read(ref _connected) != 0)
            RaiseEventSafely(LoginCompleted);
    }

    internal void OnCursorChangedInternal(HvRdpCursorUpdate update)
        => RaiseEventSafely(CursorChanged, update);

    internal void OnResizeRejectedInternal(uint errorCode)
        => RaiseEventSafely(ResizeRejected, errorCode);

    internal void SetAutoDetectMetricsInternal(uint bandwidthKbps, uint averageRttMs, uint baseRttMs)
    {
        Volatile.Write(ref _detectedBandwidthKbps, bandwidthKbps);
        Volatile.Write(ref _detectedAverageRttMs, averageRttMs);
        Volatile.Write(ref _detectedBaseRttMs, baseRttMs);
    }

    internal void RecordObservedCodecMaskInternal(uint maskBit)
        => Interlocked.Or(ref _observedGfxCodecMask, maskBit);

    private sealed class InputSinkImpl(HvRdpSession owner) : IHvRdpInputSink
    {
        public bool SupportsRelativePointer =>
            Volatile.Read(ref owner._connected) != 0 &&
            owner.SupportsInputFeature(0x0080);

        public bool SupportsUnicodeInput =>
            Volatile.Read(ref owner._connected) != 0 &&
            owner.SupportsInputFeature(0x0010);

        public bool NativeCursorMode
        {
            get => owner._compositor.NativeCursorMode;
            set
            {
                owner._compositor.NativeCursorMode = value;
                owner.NotifyCursorStateChangedCore();
            }
        }

        public bool SendScanCode(ushort scanCode, bool extended, bool down)
        {
            if (!owner.CanAcceptDisplayInput)
                return false;
            return owner._inputQueue.TryEnqueueScanCode(scanCode, extended, down);
        }

        public bool SendScanCodes(ReadOnlySpan<HvRdpKeyEvent> events)
        {
            if (!owner.CanAcceptDisplayInput)
                return false;
            return owner._inputQueue.TryEnqueueScanCodes(events);
        }

        public bool SendUnicodeKey(ushort utf16CodeUnit, bool down)
        {
            if (!owner._options.EnhancedMode || utf16CodeUnit == 0 || !SupportsUnicodeInput || !owner.CanAcceptDisplayInput)
                return false;
            return owner._inputQueue.TryEnqueue(new OutboundCommand
            {
                Kind = OutboundCommandKind.UnicodeKey,
                Code = utf16CodeUnit,
                Down = down,
            });
        }

        public bool SendPause()
        {
            if (!owner.CanAcceptDisplayInput)
                return false;
            return owner._inputQueue.TryEnqueue(new OutboundCommand
            {
                Kind = OutboundCommandKind.PauseKey,
            });
        }

        public bool SynchronizeKeyboard(HvRdpKeyboardToggleState toggles)
        {
            if (!owner.FastInputAvailable || ((uint)toggles & ~0xFu) != 0 || Volatile.Read(ref owner._connected) == 0 || Volatile.Read(ref owner._disposed) != 0)
                return false;
            return owner._inputQueue.TryEnqueue(new OutboundCommand
            {
                Kind = OutboundCommandKind.KeyboardSync,
                AuxA = (uint)toggles,
            });
        }

        public bool SendPointer(ushort x, ushort y, HvRdpPointerButton button = HvRdpPointerButton.None, bool down = false, short wheel = 0, short horizontalWheel = 0)
        {
            if (!owner.CanAcceptDisplayInput)
                return false;
            if (!owner.PointerSupported(button, horizontalWheel)) return false;
            if (down) Volatile.Write(ref owner._pointerActivity, 1);
            return owner._inputQueue.TryEnqueueAbsolutePointer(
                x,
                y,
                button,
                down,
                wheel,
                Volatile.Read(ref owner._desktopWidth),
                Volatile.Read(ref owner._desktopHeight), horizontalWheel);
        }

        public bool SendRelativePointer(short dx, short dy, HvRdpPointerButton button = HvRdpPointerButton.None, bool down = false, short wheel = 0, short horizontalWheel = 0)
        {
            if (!owner._options.EnhancedMode || !SupportsRelativePointer || !owner.CanAcceptDisplayInput)
                return false;
            if (!owner.PointerSupported(button, horizontalWheel)) return false;
            if (down) Volatile.Write(ref owner._pointerActivity, 1);
            return owner._inputQueue.TryEnqueueRelativePointer(
                dx,
                dy,
                button,
                down,
                wheel,
                Volatile.Read(ref owner._desktopWidth),
                Volatile.Read(ref owner._desktopHeight), horizontalWheel);
        }

        public bool RequestResize(int width, int height, uint desktopScale = 100)
        {
            if (!owner._options.EnhancedMode ||
                Volatile.Read(ref owner._connected) == 0 ||
                Volatile.Read(ref owner._disposed) != 0 ||
                width < HvRdpLimits.MinDesktopDimension || width > HvRdpLimits.MaxSurfaceDimension ||
                height < HvRdpLimits.MinDesktopDimension || height > HvRdpLimits.MaxSurfaceDimension ||
                (long)width * height * 4L > HvRdpLimits.MaxFrameBufferBytes ||
                desktopScale < HvRdpLimits.MinDesktopScale || desktopScale > HvRdpLimits.MaxDesktopScale)
            {
                return false;
            }

            int evenWidth = width & ~1;
            if (evenWidth < HvRdpLimits.MinDesktopDimension)
                evenWidth = HvRdpLimits.MinDesktopDimension;

            lock (owner._resizeGate)
            {
                // CAPS may arrive before the outbound loop resumes after a reconnect.
                if (owner._fallback2kLatched && owner._dispChannel!.TryUpdateReconnectTarget(evenWidth, height, desktopScale))
                    return true;

                return owner._inputQueue.TryEnqueue(new OutboundCommand
                {
                    Kind = OutboundCommandKind.DisplayResize,
                    AuxA = (uint)evenWidth | ((uint)height << 16),
                    AuxB = desktopScale,
                });
            }
        }
    }

    private bool FastInputAvailable => (Volatile.Read(ref _inputFlags) & 0x0028) != 0;

    internal void ApplyInputCapabilities(ushort flags)
        => Volatile.Write(ref _inputFlags, (flags & 0x0028) == 0 ? 0 : flags);

    private bool SupportsInputFeature(int mask)
        => _options.EnhancedMode && (Volatile.Read(ref _inputFlags) & mask) != 0;

    internal bool AllowsFastInput(in OutboundCommand command)
    {
        int flags = Volatile.Read(ref _inputFlags);
        return flags != 0 &&
            (command.Kind != OutboundCommandKind.UnicodeKey || (_options.EnhancedMode && (flags & 0x0010) != 0)) &&
            (command.Kind != OutboundCommandKind.RelativePointer || (_options.EnhancedMode && (flags & 0x0080) != 0)) &&
            PointerSupported(command.Button, command.HorizontalWheel, flags);
    }

    private bool PointerSupported(HvRdpPointerButton button, short horizontalWheel)
        => PointerSupported(button, horizontalWheel, Volatile.Read(ref _inputFlags));

    private static bool PointerSupported(HvRdpPointerButton button, short horizontalWheel, int flags)
        => (horizontalWheel == 0 || (flags & Protocol.RdpActivationAndPdu.MouseHWheel) != 0)
            && (button is not (HvRdpPointerButton.XButton1 or HvRdpPointerButton.XButton2)
                || (flags & Protocol.RdpActivationAndPdu.MouseX) != 0);

    private bool CanAcceptDisplayInput =>
        FastInputAvailable &&
        Volatile.Read(ref _disposed) == 0 &&
        Volatile.Read(ref _connected) != 0 &&
        Volatile.Read(ref _displayReady) != 0;

    partial void NotifyCursorStateChangedCore();
}

using HvRDP.Channels;
using HvRDP.Memory;
using HvRDP.Transport;

namespace HvRDP;

internal sealed partial class SessionRuntime : IAsyncDisposable, IHvRdpDiagnosticSink
{
    private readonly HvRdpSessionOptions _options;
    private readonly FrameCompositor _compositor;
    private readonly InputSinkImpl _inputSink;
    private readonly CancellationTokenSource _stopCts = new();
    private Task? _sessionTask;
    private readonly object _lifetimeGate = new();
    private TaskCompletionSource? _cleanup;
    private int _disposed;
    private int _connected;
    private int _hadLiveTransport;
    private readonly DesktopState _desktop;
    private volatile ConnectionRun _run;
    internal ConnectionRun Run => _run;
    internal SessionGraphics Graphics { get; }

    static SessionRuntime()
    {
        // Pre-warm lazily loaded BCL assemblies and the worker cleanup thread before steady-state reconnect loops.
        _ = System.Numerics.BigInteger.Zero;
        _ = System.Numerics.Vector2.Zero;
        _ = new Overlapped();
        _ = System.Net.Dns.GetHostName();
        _ = new System.Globalization.IdnMapping().GetAscii(HvRdpLimits.LoopbackHost);
        _ = new System.ComponentModel.Win32Exception(0).Message;
        var asn = new System.Formats.Asn1.AsnWriter(System.Formats.Asn1.AsnEncodingRules.DER);
        asn.WriteCharacterString(System.Formats.Asn1.UniversalTagNumber.IA5String, "a");
        WorkerReaper.EnsureStarted();
    }

    internal SessionRuntime(HvRdpSessionOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        _options = options;
        _desktop = new(options);
        _run = new(_desktop.Initial, _stopCts.Token, this);
        _quality = (int)options.Quality;
        _compositor = new FrameCompositor(options.NativeCursorMode, SignalDispatcher);
        _inputSink = new InputSinkImpl(this);
        Graphics = new(options, _compositor, SignalDispatcher, RecordObservedCodecMaskInternal, PresentDesktop, this);
        InitializeEndpoints();
    }

    public event Action<HvRdpConnectedInfo>? Connected;
    public event Action? LoginCompleted;
    public event Action<HvRdpDisconnectInfo>? Disconnected;
    public event Action<HvRdpFrame>? FrameReceived;
    public event Action<HvRdpCursorUpdate>? CursorChanged;
    public event Action<uint>? ResizeRejected;
    public event Action? DesktopScaleModeChanged;
    public event Action<uint>? GfxCapsConfirmed;
    public event Action<HvRdpDiagnosticEvent>? DiagnosticReported;

    void IHvRdpDiagnosticSink.OnDiagnostic(in HvRdpDiagnosticEvent diagnostic)
    {
        if (_options.DiagnosticSink is { } sink)
        {
            try { sink.OnDiagnostic(in diagnostic); }
            catch { }
        }
        EventDispatch.Raise(DiagnosticReported, diagnostic);
    }

    internal void EmitDiagnostic(
        HvRdpDiagnosticKind kind,
        HvRdpDiagnosticSeverity severity,
        long state = 0,
        long value = 0,
        int hresult = 0)
    {
        if (_options.DiagnosticSink is null && DiagnosticReported is null)
            return;
        IHvRdpDiagnosticSink.Report(this, kind, severity, state, value, hresult);
    }

    public IHvRdpInputSink Input => _inputSink;

    public IHvRdpClipboardEndpoint? Clipboard => _cliprdrChannel;

    public IHvRdpAudioOutputEndpoint? AudioOutput => _rdpsndChannel;

    public IHvRdpAudioInputEndpoint? AudioInput => _audinChannel;

    private int _quality;
    private readonly object _qualityGate = new();
    private int _pointerActivity;
    private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public HvRdpQualityMode QualityMode => (HvRdpQualityMode)Volatile.Read(ref _quality);

    public bool SetQualityMode(HvRdpQualityMode quality)
    {
        if (!_options.EnhancedMode || !Enum.IsDefined(quality)) return false;
        lock (_qualityGate)
        {
            if (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _connected) == 0) return false;
            if (quality == QualityMode) return true;
            if (!_run.Outbound.TryEnqueue(new() { Kind = OutboundItem.Operation.ChangeQuality })) return false;
            Volatile.Write(ref _quality, (int)quality);
            return true;
        }
    }

    public uint NegotiatedGfxVersion => Volatile.Read(ref _run.GraphicsVersion);

    public uint ObservedGfxCodecMask => Volatile.Read(ref _run.ObservedCodecs);

    public bool RequiresLocalDesktopScale => Volatile.Read(ref _run.LocalScale) != 0;

    public uint DetectedBandwidthKbps => Volatile.Read(ref _run.Bandwidth);

    public uint DetectedAverageRttMs => Volatile.Read(ref _run.AverageRtt);

    public uint DetectedBaseRttMs => Volatile.Read(ref _run.BaseRtt);

    private readonly SemaphoreSlim _dispatcherSignal = new(0, int.MaxValue);
    private bool _lastDispatchedLocalDesktopScale;
    private DispChannel? _dispChannel;
    private CliprdrChannel? _cliprdrChannel;
    private RdpsndChannel? _rdpsndChannel;
    private AudinChannel? _audinChannel;
    private int _firstVideoError;
    private HvRdpProtocolException? _backgroundFatalException;

    public IDisposable SubscribeGpuFrames(Action onGpuFrameAvailable, out IHvRdpGpuFrameReader reader)
    {
        ArgumentNullException.ThrowIfNull(onGpuFrameAvailable);
        return Graphics.SubscribeGpuFrames(onGpuFrameAvailable, out reader);
    }

    public IDisposable SubscribeDirectGpuFrames(Action onGpuFrameAvailable, out IHvRdpDirectGpuFrameReader reader)
    {
        ArgumentNullException.ThrowIfNull(onGpuFrameAvailable);
        return Graphics.SubscribeDirectGpuFrames(onGpuFrameAvailable, out reader);
    }

    public HvRdpFrame? CaptureFrame()
    {
        if (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _connected) == 0)
            return null;
        Graphics.SyncGpuToCpuIfNeeded();
        return _compositor.CaptureLatestFrame();
    }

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

    public ValueTask DisposeAsync()
    {
        TaskCompletionSource completion;
        lock (_lifetimeGate)
        {
            if (_cleanup is not null) return new(_cleanup.Task);
            Volatile.Write(ref _disposed, 1);
            Graphics.StopAcceptingSubscriptions();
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
        if (await StopAndDisposeCoreAsync().ConfigureAwait(false))
        {
            // CoreCLR closes System.Threading.Thread's OS Thread and wait Event handles
            // exclusively in ThreadNative's finalizer after dedicated worker threads exit.
            await WorkerReaper.RunAsync(static () =>
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
            }).ConfigureAwait(false);
        }
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private async Task<bool> StopAndDisposeCoreAsync()
    {
        if (Volatile.Read(ref _connected) != 0 &&
            (Volatile.Read(ref _pointerActivity) != 0 || _run.Outbound.Count > 0) &&
            _run.Outbound.RequestDrainAndRelease())
        {
            try { await _released.Task.WaitAsync(TimeSpan.FromMilliseconds(150)).ConfigureAwait(false); }
            catch (TimeoutException) { }
        }
        try { _stopCts.Cancel(); } catch (AggregateException) { }
        _run.Outbound.Close();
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

        bool sweepWorkerThreads;
        try
        {
            await Graphics.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            sweepWorkerThreads = Graphics.HadWorker ||
                Volatile.Read(ref _hadLiveTransport) != 0 ||
                (_run.Transport?.HasLiveIoWorkers == true);
            _dispatcherSignal.Dispose();
            _compositor.Dispose();
            await _run.DisposeAsync().ConfigureAwait(false);
            _stopCts.Dispose();
        }

        return sweepWorkerThreads;
    }

    internal void PresentDesktop(int width, int height)
    {
        if (width <= 0 || height <= 0) return;
        _desktop.Present(width, height);
        if (_dispChannel is null) return;
        // A frame can be published between receiving the login notification and draining it.
        var run = _run;
        if (Volatile.Read(ref run.LoginPending) == 1)
            Interlocked.CompareExchange(ref run.LoginPending, 2, 1);
        _dispChannel.OnDesktopFrame();
    }

    internal void DeliverFrameToSubscribers(HvRdpFrame frame)
    {
        PresentDesktop(frame.Width, frame.Height);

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

    internal void OnConnectedInternal(HvRdpConnectedInfo info)
    {
        if (Interlocked.Exchange(ref _connected, 1) == 0)
            EventDispatch.Raise(Connected, info);
    }

    internal void OnLoginCompletedInternal()
    {
        if (Volatile.Read(ref _connected) == 0 || Interlocked.Exchange(ref _run.LoginDispatched, 1) != 0) return;
        _dispChannel?.OnLoginCompleted();
        EventDispatch.Raise(LoginCompleted);
    }

    internal void OnCursorChangedInternal(HvRdpCursorUpdate update)
        => EventDispatch.Raise(CursorChanged, update);

    internal void OnResizeRejectedInternal(uint errorCode)
        => _dispChannel?.RejectResize(errorCode);

    internal void RecordObservedCodecMaskInternal(uint maskBit)
    {
        uint previous = Interlocked.Or(ref _run.ObservedCodecs, maskBit);
        if ((previous & maskBit) == 0)
        {
            EmitDiagnostic(
                HvRdpDiagnosticKind.GfxCodecObserved,
                HvRdpDiagnosticSeverity.Information,
                state: maskBit,
                value: previous | maskBit);
        }
    }

    private bool FastInputAvailable => (Volatile.Read(ref _run.InputFlags) & 0x0028) != 0;

    private bool SupportsInputFeature(int mask)
        => _options.EnhancedMode && (Volatile.Read(ref _run.InputFlags) & mask) != 0;

    internal bool AllowsFastInput(in OutboundCommand command)
    {
        int flags = Volatile.Read(ref _run.InputFlags);
        return flags != 0 &&
            (command.Kind != OutboundCommandKind.UnicodeKey || (_options.EnhancedMode && (flags & 0x0010) != 0)) &&
            (command.Kind != OutboundCommandKind.RelativePointer || (_options.EnhancedMode && (flags & 0x0080) != 0)) &&
            PointerSupported(command.Button, command.HorizontalWheel, flags);
    }

    private bool PointerSupported(HvRdpPointerButton button, short horizontalWheel)
        => PointerSupported(button, horizontalWheel, Volatile.Read(ref _run.InputFlags));

    private static bool PointerSupported(HvRdpPointerButton button, short horizontalWheel, int flags)
        => (horizontalWheel == 0 || (flags & Protocol.RdpActivationAndPdu.MouseHWheel) != 0)
            && (button is not (HvRdpPointerButton.XButton1 or HvRdpPointerButton.XButton2)
                || (flags & Protocol.RdpActivationAndPdu.MouseX) != 0);

    private bool CanAcceptDisplayInput =>
        FastInputAvailable &&
        Volatile.Read(ref _disposed) == 0 &&
        Volatile.Read(ref _connected) != 0 &&
        Volatile.Read(ref _desktop.Ready) != 0;
}

using System.Runtime.InteropServices;
using HvRDP.Channels;
using HvRDP.Codecs;
using HvRDP.Graphics;
using HvRDP.Memory;
using HvRDP.Protocol;
using HvRDP.Security;
using HvRDP.Transport;

namespace HvRDP;

public sealed partial class HvRdpSession
{
    private sealed class NullGpuSubscription : IDisposable, IHvRdpGpuFrameReader
    {
        public HvRdpGpuFrame? TakeLatest() => null;
        public ulong RequestCpu() => 0;
        public void Dispose() { }
    }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateEventW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static unsafe partial nint CreateKernelEventW(
        void* lpEventAttributes,
        [MarshalAs(UnmanagedType.Bool)] bool bManualReset,
        [MarshalAs(UnmanagedType.Bool)] bool bInitialState,
        string? lpName);

    [LibraryImport("kernel32.dll", EntryPoint = "SetEvent", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetKernelEvent(nint hEvent);

    [LibraryImport("kernel32.dll", EntryPoint = "CloseHandle", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseKernelHandle(nint hObject);

    private readonly SemaphoreSlim _dispatcherSignal = new(0, int.MaxValue);
    private readonly object _gfxInitGate = new();
    private readonly object _gfxEventGate = new();
    private readonly Queue<(uint Version, bool IsConfirm)> _pendingGfxCapsEvents = new(4);
    private bool _lastDispatchedLocalDesktopScale;
    private StaticChannelMux? _staticMux;
    private DrdynvcMux? _drdynvc;
    private DispChannel? _dispChannel;
    private CliprdrChannel? _cliprdrChannel;
    private RdpsndChannel? _rdpsndChannel;
    private AudinChannel? _audinChannel;
    private GfxSurfacePipeline? _gfxPipeline;
    internal GfxSurfacePipeline? CurrentGraphics => Volatile.Read(ref _gfxPipeline);
    private GraphicsReceiveThread? _graphicsReceiver;
    private RdpgfxChannel? _graphicsChannel;
    private HvRdpQualityMode _connectionQuality;
    private VmConnectTransport? _activeTransport;
    private readonly object _stopEventGate = new();
    private nint _nativeStopEvent;
    private volatile bool _fallback2kLatched;
    private readonly object _resizeGate = new();
    private HvRdpSessionOptions _connectionOptions;
    private int _loginCompletedPending;
    private int _classicWidth, _classicHeight;
    private int _firstVideoError;
    /// <summary>First negative HRESULT returned by the hardware video decoder, or <see langword="null"/> when none occurred.</summary>
    public int? FirstVideoDecodeHResult => Volatile.Read(ref _firstVideoError) is < 0 and var hr ? hr : null;
    private HvRdpProtocolException? _backgroundFatalException;
    private uint _lastServerErrorInfo;
    private uint _activeShareId;
    private ushort _activeUserChannelId;
    private ushort _activeIoChannelId;
    private ushort _activeMessageChannelId;
    private IRdpSecurityLayer? _activeSecurityLayer;

    // Display control is also used by peers that never open a graphics channel.
    // Let a GPU subscriber or the first graphics channel request create the device.
    private sealed class GraphicsListener(HvRdpSession session) : ISingleInstanceChannel
    {
        public string ChannelName => RdpgfxChannel.DvcChannelName;

        public IDynamicChannelInstance? AcceptChannel(uint dynamicChannelId, Action<ReadOnlySpan<byte>> sendCallback)
        {
            var gfx = session.EnsureGfxPipeline();
            if (gfx is null) return null;
            var channel = session._graphicsChannel ??= new RdpgfxChannel(
                gfx, session._connectionQuality, session.OnGfxCapsUpdatedInternal);
            return channel.AcceptChannel(dynamicChannelId, sendCallback);
        }
    }

    partial void InitializeEndpointsCore()
    {
        _staticMux = new StaticChannelMux(EnqueueRawStaticChannelWrite, _options.PacketTap,
            (id, data, show) => EnqueueStaticWrite(id, data, show ? 2u : 1u));
        _drdynvc = new DrdynvcMux(_staticMux, _options.PacketTap);
        _staticMux.Register(_drdynvc);

        if (!_options.EnhancedMode)
            return;

        _drdynvc.RegisterListener(new GraphicsListener(this));
        _dispChannel = new DispChannel(SignalDispatcher, OnResizeRejectedInternal,
            () => (NegotiatedGfxVersion, CurrentGraphics?.ActiveHevc == true, _fallback2kLatched));
        _drdynvc.RegisterListener(_dispChannel);

        if (_options.RedirectClipboard)
        {
            _cliprdrChannel = new CliprdrChannel(
                _staticMux,
                SignalDispatcher,
                InjectPasteCtrlV,
                _options.RedirectFileClipboard);
            _staticMux.Register(_cliprdrChannel);
        }

        if (_options.RedirectAudioOutput)
        {
            // Enhanced mode only. Windows opens RDPDR before opening playback.
            _staticMux.Register(new RdpdrAudioGateChannel(_staticMux));
            _rdpsndChannel = new RdpsndChannel(_staticMux, SignalDispatcher);
            _staticMux.Register(_rdpsndChannel);
            _drdynvc.RegisterListener(_rdpsndChannel);
        }

        if (_options.RedirectAudioInput)
        {
            _audinChannel = new AudinChannel(SignalDispatcher);
            _drdynvc.RegisterListener(_audinChannel);
        }

        AttachEndpointsInternal(_cliprdrChannel, _rdpsndChannel, _audinChannel);
    }

    private bool InjectPasteCtrlV()
    {
        ReadOnlySpan<HvRdpKeyEvent> ctrlV =
        [
            new HvRdpKeyEvent(0x1D, Extended: false, Down: true),
            new HvRdpKeyEvent(0x2F, Extended: false, Down: true),
            new HvRdpKeyEvent(0x2F, Extended: false, Down: false),
            new HvRdpKeyEvent(0x1D, Extended: false, Down: false),
        ];
        return _inputSink.SendScanCodes(ctrlV);
    }

    internal GfxSurfacePipeline? EnsureGfxPipeline()
    {
        if (!_options.EnhancedMode || Volatile.Read(ref _disposed) != 0)
            return null;

        GfxSurfacePipeline? existing = Volatile.Read(ref _gfxPipeline);
        if (existing is not null)
            return existing;

        lock (_gfxInitGate)
        {
            if (Volatile.Read(ref _disposed) != 0)
                return null;
            if (_gfxPipeline is not null)
                return _gfxPipeline;

            var created = new GfxSurfacePipeline(
                _compositor,
                SignalDispatcher,
                RecordObservedCodecMaskInternal,
                OnGpuOutputDimensionsReady,
                softwareCodecs: new GfxSoftwareCodecProvider(),
                forceSoftwareRendering: _options.ForceSoftwareRendering,
                forceDisableH264: _options.ForceDisableH264,
                forceDisableHevc: _options.ForceDisableHevc);

            Volatile.Write(ref _gfxPipeline, created);
            return created;
        }
    }

    private void OnGpuOutputDimensionsReady(int width, int height)
    {
        Volatile.Write(ref _desktopWidth, width);
        Volatile.Write(ref _desktopHeight, height);
        Volatile.Write(ref _displayReady, 1);
    }

    internal void OnGfxCapsUpdatedInternal(uint version, bool isConfirm)
    {
        bool localScale = _options.EnhancedMode && version == RdpgfxCapVersions.V81;
        Volatile.Write(ref _negotiatedGfxVersion, version);
        Volatile.Write(ref _requiresLocalDesktopScale, localScale ? 1 : 0);

        lock (_gfxEventGate)
        {
            _pendingGfxCapsEvents.Enqueue((version, isConfirm));
        }

        SignalDispatcher();
    }

    partial void SyncGpuToCpuIfNeeded()
    {
        _ = Volatile.Read(ref _gfxPipeline)?.SyncGpuToCpuIfNeeded((ulong)Environment.TickCount64);
    }

    partial void SignalSessionStopCore()
    {
        lock (_stopEventGate)
        {
            if (_nativeStopEvent != 0)
                _ = SetKernelEvent(_nativeStopEvent);
        }

        try { _activeTransport?.Abort(); } catch { }
        SignalDispatcher();
    }

    partial void NotifyCursorStateChangedCore()
    {
        SignalDispatcher();
    }

    // The handshake hands the single reader over to the active loop. Cleanup
    // awaits both before it takes ownership of the worker.
    private GraphicsReceiveThread GetGraphicsWorker()
    {
        lock (_gfxInitGate)
            return _graphicsReceiver ??= new GraphicsReceiveThread();
    }

    private GraphicsReceiveThread? GraphicsReceiver(ushort channelId)
        => _options.EnhancedMode && channelId != 0 && channelId == _drdynvc?.StaticChannelId &&
            (CurrentGraphics?.IsHardwareD3D11 ?? !_options.ForceSoftwareRendering)
            ? GetGraphicsWorker()
            : null;

    private async partial ValueTask DisposeRuntimeResourcesCoreAsync()
    {
        GfxSurfacePipeline? gfx;
        lock (_gfxInitGate)
        {
            gfx = _gfxPipeline;
            _gfxPipeline = null;
        }
        try
        {
            if (gfx is { IsHardwareD3D11: true })
            {
                await GetGraphicsWorker();
                gfx.Dispose();
            }
            else
            {
                gfx?.Dispose();
            }
        }
        finally
        {
            if (_graphicsReceiver is { } receiver)
            {
                _graphicsReceiver = null;
                await receiver.DisposeAsync().ConfigureAwait(false);
            }
            _dispatcherSignal.Dispose();
        }
    }

    private void SignalDispatcher()
    {
        try
        {
            if (_dispatcherSignal.CurrentCount < 8)
                _dispatcherSignal.Release();
        }
        catch (ObjectDisposedException)
        {
        }
        catch (SemaphoreFullException)
        {
        }
    }

    internal void ReportBackgroundFatalError(HvRdpProtocolException ex)
    {
        if (Interlocked.CompareExchange(ref _backgroundFatalException, ex, null) is null)
        {
            SignalSessionStopCore();
            try { _stopCts.Cancel(); } catch { }
        }
    }

    private partial IDisposable SubscribeGpuFramesCore(Action onGpuFrameAvailable, out IHvRdpGpuFrameReader reader)
    {
        GfxSurfacePipeline? gfx = EnsureGfxPipeline();
        if (gfx is not null && gfx.IsHardwareD3D11)
            return gfx.SubscribeGpuFrames(onGpuFrameAvailable, out reader);

        var sub = new NullGpuSubscription();
        reader = sub;
        return sub;
    }

    private static int DeviceFailureStatus(Exception error, GfxSurfacePipeline gfx)
    {
        if (error.InnerException is DxgiVideoMftDecoder.VideoDecodeFailure { Status: int hr }
            && GfxSurfacePipeline.IsDeviceLoss(hr)) return hr;
        return GfxSurfacePipeline.IsDeviceLoss(error.HResult) ? error.HResult : gfx.DeviceStatus;
    }

    private async Task RunSessionAsync(CancellationToken cancellationToken, Func<(Stream Read, Stream Write)>? testStreams)
    {
        HvRdpDisconnectInfo disconnectInfo;
        try
        {
            if (_options.EnhancedMode)
                _connectionOptions = FitConnection(_options.Width, _options.Height, _options.DesktopScale);

            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                bool graphicsDisconnect;
                int deviceFailure = 0;
                try
                {
                    try
                    {
                        graphicsDisconnect = await RunConnectionAsync(cancellationToken, testStreams).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (!cancellationToken.IsCancellationRequested &&
                        Volatile.Read(ref _disposed) == 0 && CurrentGraphics is { IsHardwareD3D11: true } gfx)
                    {
                        await GetGraphicsWorker();
                        deviceFailure = DeviceFailureStatus(ex, gfx);
                        if (!GfxSurfacePipeline.IsDeviceLoss(deviceFailure) || !gfx.RecoverDevice(deviceFailure)) throw;
                        Interlocked.Exchange(ref _rehandshake, 0);
                        TryPrepareFallback(qualityChange: true);
                        continue;
                    }
                }
                catch (HvRdpProtocolException ex) when (ex.InnerException is DxgiVideoMftDecoder.VideoDecodeFailure failure)
                {
                    if (failure.Status is int hr) Interlocked.CompareExchange(ref _firstVideoError, hr, 0);
                    if (cancellationToken.IsCancellationRequested || Volatile.Read(ref _disposed) != 0 ||
                        _gfxPipeline?.DisableFailedVideoDecoders() != true)
                        throw;
                    // The failed connection has stopped. Drop its surfaces and negotiate once without video.
                    Interlocked.Exchange(ref _rehandshake, 0);
                    TryPrepareFallback(qualityChange: true);
                    continue;
                }
                if (CurrentGraphics is { IsHardwareD3D11: true } && (graphicsDisconnect || Volatile.Read(ref _rehandshake) != 0))
                    await GetGraphicsWorker();
                if (Interlocked.Exchange(ref _rehandshake, 0) != 0 && !cancellationToken.IsCancellationRequested)
                {
                    TryPrepareFallback(qualityChange: true);
                    continue;
                }
                if (!graphicsDisconnect || !_options.EnhancedMode || _fallback2kLatched ||
                    cancellationToken.IsCancellationRequested || Volatile.Read(ref _disposed) != 0 || !TryPrepareFallback())
                    break;
            }

            bool callerCancelled = cancellationToken.IsCancellationRequested || Volatile.Read(ref _disposed) != 0;
            disconnectInfo = new HvRdpDisconnectInfo(
                callerCancelled ? HvRdpErrorCode.Cancelled : HvRdpErrorCode.None,
                Volatile.Read(ref _lastServerErrorInfo),
                null,
                CancelledByCaller: callerCancelled);
        }
        catch (HvRdpProtocolException pex)
        {
            disconnectInfo = new HvRdpDisconnectInfo(
                pex.ErrorCode,
                Volatile.Read(ref _lastServerErrorInfo),
                pex.Message,
                CancelledByCaller: false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested || Volatile.Read(ref _disposed) != 0)
        {
            disconnectInfo = new HvRdpDisconnectInfo(
                HvRdpErrorCode.Cancelled,
                Volatile.Read(ref _lastServerErrorInfo),
                null,
                CancelledByCaller: true);
        }
        catch (Exception ex)
        {
            HvRdpProtocolException? bg = _backgroundFatalException;
            if (bg is not null)
            {
                disconnectInfo = new HvRdpDisconnectInfo(bg.ErrorCode, Volatile.Read(ref _lastServerErrorInfo), bg.Message, CancelledByCaller: false);
            }
            else
            {
                disconnectInfo = new HvRdpDisconnectInfo(
                    HvRdpErrorCode.InternalError,
                    Volatile.Read(ref _lastServerErrorInfo),
                    ex.Message,
                    CancelledByCaller: false);
            }
        }
        finally
        {
            Volatile.Write(ref _connected, 0);
            Volatile.Write(ref _displayReady, 0);
            try { DrainChannelEventsOutsideLocks(); } catch { }
        }

        RaiseEventSafely(Disconnected, ClassifyDisconnect(disconnectInfo));
    }

    private HvRdpDisconnectInfo ClassifyDisconnect(HvRdpDisconnectInfo result)
        => Volatile.Read(ref _backgroundFatalException) is { } error
            ? new(error.ErrorCode, Volatile.Read(ref _lastServerErrorInfo), error.Message, CancelledByCaller: false)
            : result;

    internal void ApplyActivation(DemandActiveInfo demand)
    {
        _classicWidth = demand.DesktopWidth > 0 ? demand.DesktopWidth : _connectionOptions.Width;
        _classicHeight = demand.DesktopHeight > 0 ? demand.DesktopHeight : _connectionOptions.Height;
        ApplyInputCapabilities(demand.ServerSupportsFastPathInput ? demand.ServerInputFlags : (ushort)0);
    }

    private HvRdpSessionOptions FitConnection(int width, int height, uint scale)
    {
        var size = DispChannel.FitDesktop(NegotiatedGfxVersion, width & ~1, height, false, _fallback2kLatched);
        return _options with { Width = size.Width, Height = size.Height, DesktopScale = scale };
    }

    // Both I/O loops and the dispatcher have stopped. No packet from the old MCS
    // channel IDs can be reused, but a resize still in the queue supersedes DISP.
    private bool TryPrepareFallback(bool qualityChange = false)
    {
        lock (_resizeGate)
        {
            var (requested, sent) = _dispChannel!.GetDesktopState();
            requested = _inputQueue.ResetForReconnect() ?? requested;
            bool active = Volatile.Read(ref _displayReady) != 0;
            // Once output is live, the initial GCC size may be obsolete.
            bool exceedsBudget =
                (requested is { } next && DispChannel.ExceedsFallbackBudget(next.Width, next.Height)) ||
                (sent is { } layout && DispChannel.ExceedsFallbackBudget(layout.Width, layout.Height)) ||
                (active && DispChannel.ExceedsFallbackBudget(_desktopWidth, _desktopHeight)) ||
                (!active && sent is null && DispChannel.ExceedsFallbackBudget(_connectionOptions.Width, _connectionOptions.Height));
            if (!qualityChange && !exceedsBudget)
                return false;

            if (!qualityChange) _fallback2kLatched = true;
            Volatile.Write(ref _displayReady, 0);
            (int Width, int Height, uint Scale) target = requested ?? (qualityChange
                ? (_desktopWidth, _desktopHeight, _connectionOptions.DesktopScale)
                : (_options.Width, _options.Height, _options.DesktopScale));
            _connectionOptions = FitConnection(target.Width, target.Height, target.Scale);
            _desktopWidth = _connectionOptions.Width;
            _desktopHeight = _connectionOptions.Height;
            _dispChannel.PrepareReconnect(_connectionOptions.Width, _connectionOptions.Height, _connectionOptions.DesktopScale);
        }
        _graphicsChannel = null;
        _gfxPipeline?.ResetConnection(qualityChange);
        if (!qualityChange) _compositor.ResetConnection();
        lock (_gfxEventGate)
            _pendingGfxCapsEvents.Clear();
        Volatile.Write(ref _negotiatedGfxVersion, 0);
        Volatile.Write(ref _observedGfxCodecMask, 0);
        Volatile.Write(ref _requiresLocalDesktopScale, 0);
        ApplyInputCapabilities(0);
        SetAutoDetectMetricsInternal(0, 0, 0);
        _loginCompletedPending = 0;
        _lastServerErrorInfo = 0;
        _activeShareId = 0;
        _activeUserChannelId = _activeIoChannelId = _activeMessageChannelId = 0;
        _activeSecurityLayer = null;
        return true;
    }

}

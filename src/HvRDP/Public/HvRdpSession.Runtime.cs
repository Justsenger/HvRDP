using System.Runtime.InteropServices;
using HvRDP.Channels;
using HvRDP.Codecs;
using HvRDP.Graphics.D3D11;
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
    private volatile RdpgfxChannel? _graphicsChannel;
    private VmConnectTransport? _activeTransport;
    private readonly object _stopEventGate = new();
    private nint _nativeStopEvent;
    private volatile bool _fallback2kLatched;
    private volatile bool _inChannelQualityFallback;
    private readonly object _resizeGate = new();
    private HvRdpSessionOptions _connectionOptions;
    private int _qualityTimeoutQueued;
    private int _loginCompletedPending;
    private int _classicWidth, _classicHeight;
    private int _firstVideoError;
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
                gfx, session.QualityMode, session.OnGfxCapsUpdatedInternal);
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
        _qualityTimeoutQueued = 0;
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

    private async Task<bool> RunConnectionAsync(CancellationToken cancellationToken, Func<(Stream Read, Stream Write)>? testStreams)
    {
        var streams = testStreams?.Invoke();
        await using var transport = streams is { } pair
            ? new VmConnectTransport(pair.Read, pair.Write)
            : new VmConnectTransport();
        _activeTransport = transport;
        using var runtimeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        nint stopEvent = unsafeCreateManualResetEvent();
        lock (_stopEventGate)
            _nativeStopEvent = stopEvent;

        StaticChannelMux? staticMux = null;
        FbrBasicChannel? fbrChannel = null;

        try
        {
            var recvState = new TransportReadBuffer();
            var autoDetect = new RdpAutoDetect(SetAutoDetectMetricsInternal);
            IRdpSecurityLayer? securityLayer = null;
            ushort userChannelId;
            ushort ioChannelId;
            ushort messageChannelId;
            uint shareId;
            uint selectedProtocol;
            DemandActiveInfo demandInfo;

            staticMux = _staticMux ?? new StaticChannelMux(EnqueueRawStaticChannelWrite, _options.PacketTap);
            var drdynvc = _drdynvc ?? new DrdynvcMux(staticMux, _options.PacketTap);

            if (!_options.EnhancedMode)
            {
                fbrChannel = new FbrBasicChannel(
                    _compositor,
                    stopEvent,
                    SignalDispatcher,
                    ReportBackgroundFatalError);
                drdynvc.RegisterListener(fbrChannel);
            }

            // Phase 1: Bounded Connect + CredSSP + X.224 + MCS + Activation Handshake
            using (var handshakeTimeoutCts = new CancellationTokenSource(_options.ConnectTimeout))
            using (var handshakeCts = CancellationTokenSource.CreateLinkedTokenSource(runtimeCts.Token, handshakeTimeoutCts.Token))
            {
                CancellationToken hsToken = handshakeCts.Token;
                try
                {
                    if (streams is null)
                    {
                        await transport.ConnectAndUpgradeTlsAsync(_options.VmId, _options.EnhancedMode, _options.PacketTap, hsToken).ConfigureAwait(false);
                        using var credSsp = new CredSspClient();
                        await credSsp.AuthenticateAsync(transport, _options.PacketTap, hsToken).ConfigureAwait(false);
                    }

                    // Inner X.224 Connection Request (strictly no PROTOCOL_HYBRID_EX over VMMS)
                    byte[] x224Req = X224Negotiation.BuildConnectionRequest(
                        RdpNegotiationProtocols.ProtocolHybrid | RdpNegotiationProtocols.ProtocolSsl);
                    _options.PacketTap?.OnPacket(HvRdpPacketDirection.Outbound, HvRdpPacketLayer.Transport, "X224_CR", x224Req);
                    await transport.WriteAsync(x224Req, hsToken).ConfigureAwait(false);

                    ReadOnlyMemory<byte> x224RespFrame = await recvState.ReadNextPduAsync(transport, expectTpktOnly: true, hsToken).ConfigureAwait(false);
                    _options.PacketTap?.OnPacket(HvRdpPacketDirection.Inbound, HvRdpPacketLayer.Transport, "X224_CC", x224RespFrame.Span);

                    if (!X224Negotiation.TryParseConnectionConfirm(x224RespFrame.Span, out X224ConnectionConfirmResult x224Res))
                        throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Malformed inner X.224 Connection Confirm PDU.");

                    if (!x224Res.IsSuccess)
                    {
                        throw new HvRdpProtocolException(
                            HvRdpErrorCode.SecurityLayerFailed,
                            $"Guest RDP server rejected inner X.224 negotiation with failure code 0x{x224Res.FailureCode:X8}.");
                    }

                    selectedProtocol = x224Res.SelectedProtocol;
                    if (selectedProtocol == RdpNegotiationProtocols.ProtocolSsl)
                    {
                        recvState.EnsureNoUnreadBytesBeforeTlsUpgrade();
                        await transport.UpgradeInnerTlsAsync(hsToken).ConfigureAwait(false);
                    }

                    // T.125 MCS Connect-Initial + T.124 GCC Conference Create Request
                    byte[] gccReq = GccConference.BuildConferenceCreateRequest(
                        _connectionOptions.Width,
                        _connectionOptions.Height,
                        _connectionOptions.DesktopScale,
                        selectedProtocol,
                        _options.EnhancedMode,
                        staticMux.GetDefinitions());
                    byte[] mcsConnectInitial = McsSession.BuildConnectInitialTpkt(gccReq);
                    _options.PacketTap?.OnPacket(HvRdpPacketDirection.Outbound, HvRdpPacketLayer.Transport, "MCS_CONNECT_INITIAL", mcsConnectInitial);
                    await transport.WriteAsync(mcsConnectInitial, hsToken).ConfigureAwait(false);

                    ReadOnlyMemory<byte> mcsConnectResp = await recvState.ReadNextPduAsync(transport, expectTpktOnly: true, hsToken).ConfigureAwait(false);
                    _options.PacketTap?.OnPacket(HvRdpPacketDirection.Inbound, HvRdpPacketLayer.Transport, "MCS_CONNECT_RESPONSE", mcsConnectResp.Span);

                    if (!McsSession.TryParseConnectResponseTpkt(mcsConnectResp.Span, out ServerGccConferenceInfo gccResp))
                        throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Failed to parse MCS Connect-Response / GCC ConferenceCreateResponse.");

                    ioChannelId = gccResp.IoChannelId;
                    messageChannelId = gccResp.MessageChannelId;
                    _activeIoChannelId = ioChannelId;
                    _activeMessageChannelId = messageChannelId;
                    staticMux.BindServerChannelIds(gccResp.StaticChannelIds);

                    // MCS Erect Domain + Attach User
                    await transport.WriteAsync(McsSession.BuildErectDomainRequestTpkt(), hsToken).ConfigureAwait(false);
                    await transport.WriteAsync(McsSession.BuildAttachUserRequestTpkt(), hsToken).ConfigureAwait(false);

                    ReadOnlyMemory<byte> attachConfirm = await recvState.ReadNextPduAsync(transport, expectTpktOnly: true, hsToken).ConfigureAwait(false);
                    if (!McsSession.TryParseAttachUserConfirmTpkt(attachConfirm.Span, out userChannelId))
                        throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Failed to parse MCS AttachUserConfirm.");
                    _activeUserChannelId = userChannelId;

                    if (!gccResp.SkipChannelJoinSupported)
                    {
                        await JoinMcsChannelAsync(transport, recvState, userChannelId, userChannelId, hsToken).ConfigureAwait(false);
                        await JoinMcsChannelAsync(transport, recvState, userChannelId, ioChannelId, hsToken).ConfigureAwait(false);
                        foreach (ushort chId in gccResp.StaticChannelIds)
                        {
                            if (chId != 0 && chId != ioChannelId && chId != userChannelId)
                                await JoinMcsChannelAsync(transport, recvState, userChannelId, chId, hsToken).ConfigureAwait(false);
                        }
                        if (messageChannelId != 0 &&
                            messageChannelId != ioChannelId &&
                            messageChannelId != userChannelId &&
                            Array.IndexOf(gccResp.StaticChannelIds, messageChannelId) < 0)
                        {
                            await JoinMcsChannelAsync(transport, recvState, userChannelId, messageChannelId, hsToken).ConfigureAwait(false);
                        }
                    }

                    if (selectedProtocol == RdpNegotiationProtocols.ProtocolRdp &&
                        (gccResp.EncryptionLevel != 0 || gccResp.EncryptionMethod != 0))
                    {
                        securityLayer = StandardRdpSecurity.CreateClientHandshake(
                            gccResp.EncryptionMethod,
                            gccResp.EncryptionLevel,
                            gccResp.ServerRandom,
                            gccResp.ServerCertificateBlob,
                            out byte[] secExchangePayload);
                        byte[] secExchangeTpkt = McsSession.BuildSendDataRequestTpkt(userChannelId, ioChannelId, secExchangePayload);
                        _options.PacketTap?.OnPacket(HvRdpPacketDirection.Outbound, HvRdpPacketLayer.Transport, "SEC_EXCHANGE", secExchangePayload);
                        await transport.WriteAsync(secExchangeTpkt, hsToken).ConfigureAwait(false);
                    }

                    // Send Client Info PDU (strictly empty domain/user/password)
                    byte[] clientInfoPayload = RdpActivationAndPdu.BuildClientInfoMcsPayload(_options, securityLayer);
                    await transport.WriteAsync(McsSession.BuildSendDataRequestTpkt(userChannelId, ioChannelId, clientInfoPayload), hsToken).ConfigureAwait(false);

                    // Await Licensing + Connect-Time Auto-Detect + Demand Active PDU
                    var fastPath = new FastPathCodec();
                    var updateBridge = new FastPathUpdateBridge(this);
                    demandInfo = await WaitForDemandActiveAsync(
                        transport,
                        recvState,
                        staticMux,
                        fastPath,
                        updateBridge,
                        autoDetect,
                        userChannelId,
                        ioChannelId,
                        messageChannelId,
                        securityLayer,
                        hsToken,
                        gccResp.ServerCertificateBlob).ConfigureAwait(false);

                    shareId = demandInfo.ShareId;
                    Volatile.Write(ref _activeShareId, shareId);
                    _activeSecurityLayer = securityLayer;
                    await SendActivationFinalizationAsync(transport, demandInfo, userChannelId, ioChannelId, securityLayer, hsToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (handshakeTimeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
                {
                    throw new HvRdpProtocolException(
                        HvRdpErrorCode.Timeout,
                        $"RDP handshake with VMMS timed out after {_options.ConnectTimeout.TotalSeconds:F1}s.");
                }
            }

            ApplyActivation(demandInfo);
            OnConnectedInternal(new HvRdpConnectedInfo(
                EnhancedMode: _options.EnhancedMode,
                SupportsUnicodeInput: FastInputAvailable && _options.EnhancedMode && demandInfo.ServerSupportsUnicodeInput,
                SupportsRelativePointer: FastInputAvailable && _options.EnhancedMode && demandInfo.ServerSupportsRelativePointer,
                SelectedProtocol: selectedProtocol));

            return await RunActiveConnectionAsync(transport, recvState, staticMux, autoDetect,
                userChannelId, ioChannelId, messageChannelId, shareId, securityLayer, runtimeCts).ConfigureAwait(false);
        }
        finally
        {
            // Closing drdynvc calls RdpgfxChannel.OnClose, which releases the
            // surface decoders before the outer session is disposed.
            if (CurrentGraphics is { IsHardwareD3D11: true }) await GetGraphicsWorker();
            try { staticMux?.DisconnectAll(); } catch { }
            try { fbrChannel?.Dispose(); } catch { }
            _activeTransport = null;
            lock (_stopEventGate)
            {
                _nativeStopEvent = 0;
                _ = CloseKernelHandle(stopEvent);
            }
        }

        static unsafe nint unsafeCreateManualResetEvent()
        {
            nint h = CreateKernelEventW(null, true, false, null);
            if (h == 0)
                throw new OutOfMemoryException("CreateEventW failed for session stop handle.");
            return h;
        }
    }

    private async Task<bool> RunActiveConnectionAsync(VmConnectTransport transport, TransportReadBuffer recvState,
        StaticChannelMux staticMux, RdpAutoDetect autoDetect, ushort userChannelId, ushort ioChannelId,
        ushort messageChannelId, uint shareId, IRdpSecurityLayer? securityLayer, CancellationTokenSource runtimeCts)
    {
        // Drain any cursor/frame queued during handshake before entering steady state
        SignalDispatcher();

        // Phase 2: 3-Loop Active Session Architecture
        var inboundTask = RunInboundLoopAsync(
            transport,
            recvState,
            staticMux,
            autoDetect,
            userChannelId,
            ioChannelId,
            messageChannelId,
            shareId,
            securityLayer,
            runtimeCts);

        var outboundTask = RunOutboundLoopAsync(
            transport,
            userChannelId,
            securityLayer,
            runtimeCts.Token);

        var dispatcherTask = RunDispatcherLoopAsync(runtimeCts.Token);

        Task completed = await Task.WhenAny(inboundTask, outboundTask, dispatcherTask).ConfigureAwait(false);
        runtimeCts.Cancel();
        SignalSessionStopCore();

        try
        {
            await Task.WhenAll(inboundTask, outboundTask, dispatcherTask).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!inboundTask.IsFaulted && !outboundTask.IsFaulted && !dispatcherTask.IsFaulted)
        {
            // Stopping one loop cancels its siblings.
        }
        catch when (Volatile.Read(ref _backgroundFatalException) is { } failure)
        {
            throw failure;
        }

        if (Volatile.Read(ref _backgroundFatalException) is { } fatal) throw fatal;
        if (Volatile.Read(ref _rehandshake) != 0) return false;
        await completed.ConfigureAwait(false);

        return completed == inboundTask && await inboundTask.ConfigureAwait(false);
    }

    private void EnqueueRawStaticChannelWrite(ushort channelId, byte[] packet)
        => EnqueueStaticWrite(channelId, packet, 0);

    private void EnqueueStaticWrite(ushort channelId, byte[] packet, uint fragmentation)
    {
        if (!_inputQueue.TryEnqueue(new OutboundCommand
        {
            Kind = OutboundCommandKind.RawChannelWrite,
            ChannelId = channelId,
            Payload = packet,
            AuxA = fragmentation,
        }) && Volatile.Read(ref _disposed) == 0)
            throw new HvRdpProtocolException(HvRdpErrorCode.QuotaExceeded, "Static channel send queue is full.");
    }

    internal static async Task JoinMcsChannelAsync(
        VmConnectTransport transport,
        TransportReadBuffer recvState,
        ushort userChannelId,
        ushort targetChannelId,
        CancellationToken cancellationToken)
    {
        byte[] joinReq = McsSession.BuildChannelJoinRequestTpkt(userChannelId, targetChannelId);
        await transport.WriteAsync(joinReq, cancellationToken).ConfigureAwait(false);

        ReadOnlyMemory<byte> joinResp = await recvState.ReadNextPduAsync(transport, expectTpktOnly: true, cancellationToken).ConfigureAwait(false);
        if (!McsSession.TryParseChannelJoinConfirmTpkt(joinResp.Span, out ushort confirmedId) || confirmedId != targetChannelId)
        {
            throw new HvRdpProtocolException(
                HvRdpErrorCode.ProtocolViolation,
                $"MCS ChannelJoinConfirm failed for channel {targetChannelId}.");
        }
    }

    internal async Task<DemandActiveInfo> WaitForDemandActiveAsync(
        VmConnectTransport transport,
        TransportReadBuffer recvState,
        StaticChannelMux staticMux,
        FastPathCodec fastPath,
        IFastPathUpdateSink updateBridge,
        RdpAutoDetect autoDetect,
        ushort userChannelId,
        ushort ioChannelId,
        ushort messageChannelId,
        IRdpSecurityLayer? securityLayer,
        CancellationToken cancellationToken,
        ReadOnlyMemory<byte> fallbackServerCertificateBlob = default)
    {
        var slowBatch = new List<ParsedSlowPathPdu>(4);
        var licensing = new RdpClientLicensing(fallbackServerCertificateBlob.Span);
        bool licensingCompleted = false;
        while (true)
        {
            var (header, frame) = await recvState.ReadNextFramedPduAsync(transport, cancellationToken).ConfigureAwait(false);
            autoDetect.RecordInboundFrameBytes(frame.Length);

            if (header.Kind == FramedPduKind.FastPath)
            {
                _options.PacketTap?.OnPacket(HvRdpPacketDirection.Inbound, HvRdpPacketLayer.FastPath, "FASTPATH", frame.Span);
                fastPath.ProcessFastPathOutputFrame(frame, header.HeaderLength, securityLayer, updateBridge);
                continue;
            }

            if (!McsSession.TryInspectDomainPduTpkt(frame, out McsDomainPduType mcsType, out McsSendDataIndication sendData, out ushort discReason))
                throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Malformed MCS Domain PDU while awaiting Demand Active.");

            if (mcsType == McsDomainPduType.DisconnectProviderUltimatum)
            {
                throw new HvRdpProtocolException(
                    HvRdpErrorCode.ProtocolViolation,
                    $"VMMS/guest disconnected with MCS DisconnectProviderUltimatum (reason={discReason}) before Demand Active.");
            }

            if (mcsType != McsDomainPduType.SendDataIndication)
                continue;

            if (messageChannelId != 0 && sendData.ChannelId == messageChannelId)
            {
                _options.PacketTap?.OnPacket(HvRdpPacketDirection.Inbound, HvRdpPacketLayer.Transport, "MCS_MSGCHANNEL", sendData.Payload.Span);
                if (!autoDetect.TryProcessMessageChannelPayload(sendData.Payload.Span, securityLayer, (ulong)Environment.TickCount64, out byte[]? autoRsp))
                    throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Malformed Auto-Detect / MessageChannel PDU during handshake.");

                if (autoRsp is not null)
                {
                    _options.PacketTap?.OnPacket(HvRdpPacketDirection.Outbound, HvRdpPacketLayer.Transport, "AUTODETECT_RSP", autoRsp);
                    await transport.WriteMcsSendDataAsync(userChannelId, messageChannelId, RdpActivationAndPdu.SecAutodetectRsp, autoRsp, securityLayer, cancellationToken).ConfigureAwait(false);
                }
                continue;
            }

            if (sendData.ChannelId != ioChannelId)
            {
                if (GraphicsReceiver(sendData.ChannelId) is { } receiver)
                    await receiver;
                _ = staticMux.TryProcessChannelData(sendData.ChannelId, sendData.Payload.Span, securityLayer);
                continue;
            }

            _options.PacketTap?.OnPacket(HvRdpPacketDirection.Inbound, HvRdpPacketLayer.Transport, "SLOWPATH_IO", sendData.Payload.Span);

            if (!RdpActivationAndPdu.TryParseSlowPathIoPayloads(
                sendData.Payload,
                expectBasicSecurityHeader: !licensingCompleted,
                securityLayer,
                out bool isLicensing,
                slowBatch))
            {
                throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Malformed RDP Slow-Path PDU before Demand Active.");
            }

            if (isLicensing)
            {
                if (slowBatch.Count == 0 || slowBatch[0].Kind != SlowPathDataPduKind.Licensing)
                    throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Malformed RDP Licensing PDU before Demand Active.");

                if (!licensing.TryProcessServerPacket(slowBatch[0].UpdatePayload.Span, out byte[]? licRsp, out bool licDone))
                {
                    throw new HvRdpProtocolException(
                        HvRdpErrorCode.SecurityLayerFailed,
                        "RDP client licensing handshake ([MS-RDPELE]) failed or was aborted by server.");
                }

                if (licRsp is not null)
                {
                    ushort outLicFlags = securityLayer is { IsEncrypted: true }
                        ? (ushort)(RdpActivationAndPdu.SecLicensePkt | RdpActivationAndPdu.SecLicenseEncryptCs)
                        : RdpActivationAndPdu.SecLicensePkt;
                    _options.PacketTap?.OnPacket(HvRdpPacketDirection.Outbound, HvRdpPacketLayer.Transport, "LICENSE_RSP", licRsp);
                    await transport.WriteMcsSendDataAsync(userChannelId, ioChannelId, outLicFlags, licRsp, securityLayer, cancellationToken).ConfigureAwait(false);
                }

                if (licDone)
                    licensingCompleted = true;
                continue;
            }

            foreach (ParsedSlowPathPdu slowPdu in slowBatch)
            {
                if (slowPdu.Kind == SlowPathDataPduKind.SetErrorInfo && slowPdu.ErrorInfoCode != 0)
                    Volatile.Write(ref _lastServerErrorInfo, slowPdu.ErrorInfoCode);

                if (slowPdu.Kind == SlowPathDataPduKind.AutoDetectRequest)
                {
                    if (!autoDetect.TryProcessRequestPdu(slowPdu.UpdatePayload.Span, (ulong)Environment.TickCount64, out byte[]? autoRsp))
                        throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Malformed Slow-Path Auto-Detect Request PDU before Demand Active.");

                    if (autoRsp is not null)
                    {
                        ushort targetCh = messageChannelId != 0 ? messageChannelId : ioChannelId;
                        _options.PacketTap?.OnPacket(HvRdpPacketDirection.Outbound, HvRdpPacketLayer.Transport, "AUTODETECT_RSP", autoRsp);
                        await transport.WriteMcsSendDataAsync(userChannelId, targetCh, RdpActivationAndPdu.SecAutodetectRsp, autoRsp, securityLayer, cancellationToken).ConfigureAwait(false);
                    }
                    continue;
                }

                if (slowPdu.Kind == SlowPathDataPduKind.AutoDetectResponse)
                {
                    if (!autoDetect.TryProcessResponsePdu(slowPdu.UpdatePayload.Span))
                        throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Malformed Slow-Path Auto-Detect Response PDU before Demand Active.");
                    continue;
                }

                if (slowPdu.Kind == SlowPathDataPduKind.DemandActive)
                    return slowPdu.DemandActive;
            }
        }
    }

    private async Task SendActivationFinalizationAsync(
        VmConnectTransport transport,
        DemandActiveInfo demand,
        ushort userChannelId,
        ushort ioChannelId,
        IRdpSecurityLayer? securityLayer,
        CancellationToken cancellationToken)
    {
        byte[] confirm = RdpActivationAndPdu.BuildConfirmActiveMcsPayload(demand, userChannelId, _connectionOptions, securityLayer, wrapWithSecurityLayer: false);
        await transport.WriteMcsSendDataAsync(userChannelId, ioChannelId, 0, confirm, securityLayer, cancellationToken).ConfigureAwait(false);

        byte[] sync = RdpActivationAndPdu.BuildSynchronizeMcsPayload(demand.ShareId, userChannelId, securityLayer: null);
        await transport.WriteMcsSendDataAsync(userChannelId, ioChannelId, 0, sync, securityLayer, cancellationToken).ConfigureAwait(false);

        byte[] coop = RdpActivationAndPdu.BuildControlMcsPayload(demand.ShareId, userChannelId, action: 0x0004, securityLayer: null);
        await transport.WriteMcsSendDataAsync(userChannelId, ioChannelId, 0, coop, securityLayer, cancellationToken).ConfigureAwait(false);

        byte[] reqCtrl = RdpActivationAndPdu.BuildControlMcsPayload(demand.ShareId, userChannelId, action: 0x0001, securityLayer: null);
        await transport.WriteMcsSendDataAsync(userChannelId, ioChannelId, 0, reqCtrl, securityLayer, cancellationToken).ConfigureAwait(false);

        byte[] fontList = RdpActivationAndPdu.BuildFontListMcsPayload(demand.ShareId, userChannelId, securityLayer: null);
        await transport.WriteMcsSendDataAsync(userChannelId, ioChannelId, 0, fontList, securityLayer, cancellationToken).ConfigureAwait(false);
    }

    private async Task<bool> RunInboundLoopAsync(
        VmConnectTransport transport,
        TransportReadBuffer recvState,
        StaticChannelMux staticMux,
        RdpAutoDetect autoDetect,
        ushort userChannelId,
        ushort ioChannelId,
        ushort messageChannelId,
        uint initialShareId,
        IRdpSecurityLayer? securityLayer,
        CancellationTokenSource runtimeCts)
    {
        CancellationToken token = runtimeCts.Token;
        bool graphicsFailure = false;
        uint currentShareId = initialShareId;
        var fastPath = new FastPathCodec();
        var updateBridge = new FastPathUpdateBridge(this);

        var slowBatch = new List<ParsedSlowPathPdu>(4);
        while (!token.IsCancellationRequested)
        {
            FramedPduHeader header;
            ReadOnlyMemory<byte> frame;
            try
            {
                (header, frame) = await recvState.TryReadNextFramedPduOrEofAsync(transport, token).ConfigureAwait(false);
            }
            catch (IOException) when (graphicsFailure && !token.IsCancellationRequested)
            {
                return true;
            }
            if (frame.IsEmpty)
                return graphicsFailure;

            autoDetect.RecordInboundFrameBytes(frame.Length);

            if (header.Kind == FramedPduKind.FastPath)
            {
                _options.PacketTap?.OnPacket(HvRdpPacketDirection.Inbound, HvRdpPacketLayer.FastPath, "FASTPATH", frame.Span);
                fastPath.ProcessFastPathOutputFrame(frame, header.HeaderLength, securityLayer, updateBridge);
                continue;
            }

            if (!McsSession.TryInspectDomainPduTpkt(frame, out McsDomainPduType mcsType, out McsSendDataIndication sendData, out _))
                throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Malformed steady-state MCS Domain PDU.");

            if (mcsType == McsDomainPduType.DisconnectProviderUltimatum)
                return graphicsFailure;

            if (mcsType != McsDomainPduType.SendDataIndication)
                continue;

            if (messageChannelId != 0 && sendData.ChannelId == messageChannelId)
            {
                _options.PacketTap?.OnPacket(HvRdpPacketDirection.Inbound, HvRdpPacketLayer.Transport, "MCS_MSGCHANNEL", sendData.Payload.Span);
                if (!autoDetect.TryProcessMessageChannelPayload(sendData.Payload.Span, securityLayer, (ulong)Environment.TickCount64, out byte[]? autoRsp))
                    throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Malformed steady-state Auto-Detect / MessageChannel PDU.");

                if (autoRsp is not null)
                {
                    _options.PacketTap?.OnPacket(HvRdpPacketDirection.Outbound, HvRdpPacketLayer.Transport, "AUTODETECT_RSP", autoRsp);
                    await transport.WriteMcsSendDataAsync(userChannelId, messageChannelId, RdpActivationAndPdu.SecAutodetectRsp, autoRsp, securityLayer, token).ConfigureAwait(false);
                }
                continue;
            }

            if (sendData.ChannelId != ioChannelId)
            {
                if (GraphicsReceiver(sendData.ChannelId) is { } receiver)
                    await receiver;
                _ = staticMux.TryProcessChannelData(sendData.ChannelId, sendData.Payload.Span, securityLayer);
                continue;
            }

            _options.PacketTap?.OnPacket(HvRdpPacketDirection.Inbound, HvRdpPacketLayer.Transport, "SLOWPATH_IO", sendData.Payload.Span);

            if (!RdpActivationAndPdu.TryParseSlowPathIoPayloads(
                sendData.Payload,
                expectBasicSecurityHeader: false,
                securityLayer,
                out bool isLicensing,
                slowBatch))
            {
                throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Malformed steady-state Slow-Path Share Data PDU.");
            }

            if (isLicensing)
                continue;

            foreach (ParsedSlowPathPdu slowPdu in slowBatch)
            {
                switch (slowPdu.Kind)
                {
                    case SlowPathDataPduKind.DeactivateAll:
                        ApplyInputCapabilities(0);
                        updateBridge.ResetFrame();
                        fastPath.Reset();
                        break;

                    case SlowPathDataPduKind.DemandActive:
                        currentShareId = slowPdu.DemandActive.ShareId;
                        Volatile.Write(ref _activeShareId, currentShareId);
                        ApplyInputCapabilities(0);
                        updateBridge.ResetFrame();
                        await SendActivationFinalizationAsync(transport, slowPdu.DemandActive, userChannelId, ioChannelId, securityLayer, token).ConfigureAwait(false);
                        ApplyActivation(slowPdu.DemandActive);
                        break;

                    case SlowPathDataPduKind.SaveSessionInfo:
                        // INFOTYPE_LOGON (0), INFOTYPE_LOGON_LONG (1), INFOTYPE_LOGON_PLAINNOTIFY (2)
                        if (slowPdu.SaveSessionInfoType <= 2u)
                        {
                            Interlocked.Exchange(ref _loginCompletedPending, 1);
                            SignalDispatcher();
                        }
                        break;

                    case SlowPathDataPduKind.SetErrorInfo:
                        graphicsFailure = slowPdu.ErrorInfoCode == 0x0000112Fu;
                        // Some peers fail while recreating surfaces before CAPS_CONFIRM.
                        // Capture the pending change before channel teardown clears its deadline.
                        if (graphicsFailure && _graphicsChannel is { IsSwitching: true })
                        {
                            _inChannelQualityFallback = true;
                            Volatile.Write(ref _rehandshake, 1);
                            return false;
                        }
                        if (slowPdu.ErrorInfoCode != 0)
                            Volatile.Write(ref _lastServerErrorInfo, slowPdu.ErrorInfoCode);
                        break;

                    case SlowPathDataPduKind.Update:
                        fastPath.ProcessSlowPathUpdatePayload(slowPdu.UpdatePayload, updateBridge);
                        break;

                    case SlowPathDataPduKind.AutoDetectRequest:
                    {
                        if (!autoDetect.TryProcessRequestPdu(slowPdu.UpdatePayload.Span, (ulong)Environment.TickCount64, out byte[]? autoRsp))
                            throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Malformed Slow-Path Auto-Detect Request PDU.");

                        if (autoRsp is not null)
                        {
                            _options.PacketTap?.OnPacket(HvRdpPacketDirection.Outbound, HvRdpPacketLayer.Transport, "AUTODETECT_RSP", autoRsp);
                            if (messageChannelId != 0)
                            {
                                await transport.WriteMcsSendDataAsync(userChannelId, messageChannelId, RdpActivationAndPdu.SecAutodetectRsp, autoRsp, securityLayer, token).ConfigureAwait(false);
                            }
                            else if (currentShareId != 0)
                            {
                                byte[] shareRsp = RdpActivationAndPdu.BuildAutoDetectResponseShareDataPayload(currentShareId, userChannelId, autoRsp, securityLayer: null);
                                await transport.WriteMcsSendDataAsync(userChannelId, ioChannelId, 0, shareRsp, securityLayer, token).ConfigureAwait(false);
                            }
                            else
                            {
                                await transport.WriteMcsSendDataAsync(userChannelId, ioChannelId, RdpActivationAndPdu.SecAutodetectRsp, autoRsp, securityLayer, token).ConfigureAwait(false);
                            }
                        }
                        break;
                    }

                    case SlowPathDataPduKind.AutoDetectResponse:
                    {
                        if (!autoDetect.TryProcessResponsePdu(slowPdu.UpdatePayload.Span))
                            throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Malformed Slow-Path Auto-Detect Response PDU.");
                        break;
                    }
                }
            }
        }
        return false;
    }

    private async Task RunOutboundLoopAsync(
        VmConnectTransport transport,
        ushort userChannelId,
        IRdpSecurityLayer? securityLayer,
        CancellationToken cancellationToken)
    {
        var held = new Dictionary<HvRdpPointerButton, OutboundCommand>();
        async Task ReleaseAsync()
        {
            foreach (var press in held.Values)
            {
                var release = press;
                release.Down = false;
                release.DeltaX = release.DeltaY = 0;
                release.X = (ushort)Math.Min(press.X, _desktopWidth - 1);
                release.Y = (ushort)Math.Min(press.Y, _desktopHeight - 1);
                if (AllowsFastInput(release))
                    await transport.WriteFastPathInputAsync(release, securityLayer, _options.PacketTap, cancellationToken).ConfigureAwait(false);
            }
            held.Clear();
        }

        while (!cancellationToken.IsCancellationRequested && await _inputQueue.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
        {
            while (!cancellationToken.IsCancellationRequested && _inputQueue.TryDequeue(out OutboundCommand cmd))
            {
                switch (cmd.Kind)
                {
                    case OutboundCommandKind.ScanCode:
                    case OutboundCommandKind.PauseKey:
                    case OutboundCommandKind.UnicodeKey:
                    case OutboundCommandKind.KeyboardSync:
                    case OutboundCommandKind.AbsolutePointer:
                    case OutboundCommandKind.RelativePointer:
                    {
                        if (!AllowsFastInput(cmd)) break;
                        await transport.WriteFastPathInputAsync(cmd, securityLayer, _options.PacketTap, cancellationToken).ConfigureAwait(false);
                        if (cmd.Button != HvRdpPointerButton.None)
                        {
                            if (cmd.Down) held[cmd.Button] = cmd;
                            else held.Remove(cmd.Button);
                        }
                        break;
                    }

                    case OutboundCommandKind.ReleasePointers:
                        await ReleaseAsync().ConfigureAwait(false);
                        _released.TrySetResult();
                        break;
                    case OutboundCommandKind.ChangeQuality:
                    {
                        if (cmd.QualityTimer is { } queued)
                        {
                            Volatile.Write(ref _qualityTimeoutQueued, 0);
                            if (_graphicsChannel?.TryExpire(queued, Environment.TickCount64) != true)
                                break;
                        }
                        HvRdpQualityMode mode;
                        lock (_qualityGate) mode = QualityMode;
                        if (cmd.QualityTimer is null && !_inChannelQualityFallback && _graphicsChannel?.RequestQuality(mode) == true)
                        {
                            SignalDispatcher();
                            break;
                        }
                        await ReleaseAsync().ConfigureAwait(false);
                        Volatile.Write(ref _rehandshake, 1);
                        return;
                    }
                    case OutboundCommandKind.DisplayResize:
                    {
                        int reqWidth = (int)(cmd.AuxA & 0xFFFFu);
                        int reqHeight = (int)(cmd.AuxA >> 16);
                        uint reqScale = cmd.AuxB;
                        _dispChannel?.RequestResize(reqWidth, reqHeight, reqScale, (ulong)Environment.TickCount64);
                        break;
                    }

                    case OutboundCommandKind.RawChannelWrite:
                    {
                        if (cmd.Payload is { Length: > 0 } payload && cmd.ChannelId != 0)
                        {
                            if (cmd.AuxA == 0)
                                await transport.WriteMcsSendDataAsync(userChannelId, cmd.ChannelId, 0, payload, securityLayer, cancellationToken).ConfigureAwait(false);
                            else
                                for (int offset = 0; offset < payload.Length; offset += StaticChannelMux.ChannelChunkLength)
                                {
                                    byte[] part = StaticChannelMux.MakeChunk(payload, offset, cmd.AuxA == 2);
                                    await transport.WriteMcsSendDataAsync(userChannelId, cmd.ChannelId, 0, part, securityLayer, cancellationToken).ConfigureAwait(false);
                                }
                        }
                        break;
                    }
                }
            }
        }
    }

    internal async Task RunDispatcherLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            int waitMs = await DispatcherDelayAsync().ConfigureAwait(false);
            _ = await _dispatcherSignal.WaitAsync(waitMs, cancellationToken).ConfigureAwait(false);
            _ = await DispatcherDelayAsync().ConfigureAwait(false);
            DrainPendingCallbacksOutsideLocks();
        }
    }

    private async ValueTask<int> DispatcherDelayAsync()
    {
        // Use one snapshot. A newly published pipeline must not accidentally be
        // polled on this thread between the hardware check and the resize gate.
        var gfx = CurrentGraphics;
        int waitMs = gfx is { IsHardwareD3D11: true }
            ? await GetGraphicsWorker().InvokeAsync(gfx.PollDispatcher).ConfigureAwait(false)
            : gfx?.GetResizeGateWaitTimeoutMs((ulong)Environment.TickCount64) ?? Timeout.Infinite;
        ulong nowTickMs = (ulong)Environment.TickCount64;
        if (_graphicsChannel?.Timer is { } timer)
        {
            long left = timer.Deadline - (long)nowTickMs;
            if (left <= 0 && Interlocked.CompareExchange(ref _qualityTimeoutQueued, 1, 0) == 0 &&
                !_inputQueue.TryEnqueue(new() { Kind = OutboundCommandKind.ChangeQuality, QualityTimer = timer }))
                Volatile.Write(ref _qualityTimeoutQueued, 0);
            waitMs = MinTimeout(waitMs, (int)Math.Clamp(left, 50, 5000));
        }
        waitMs = MinTimeout(waitMs, _dispChannel?.GetWaitTimeoutMs(nowTickMs) ?? Timeout.Infinite);
        waitMs = MinTimeout(waitMs, _cliprdrChannel?.CheckTimeoutsAndGetWaitMs(nowTickMs) ?? Timeout.Infinite);
        return waitMs;

        static int MinTimeout(int a, int b)
        {
            if (a == Timeout.Infinite)
                return b;
            if (b == Timeout.Infinite)
                return a;
            return Math.Min(a, b);
        }
    }

    private void DrainPendingCallbacksOutsideLocks()
    {
        while (_compositor.TryPopPendingNativeCursor(out HvRdpCursorUpdate? cursorUpdate) && cursorUpdate is not null)
        {
            OnCursorChangedInternal(cursorUpdate);
        }

        while (true)
        {
            using HvRdpFrame? frame = _compositor.ProduceNextFrame();
            if (frame is null)
                break;

            _options.PacketTap?.OnFrameCommitted(frame.Sequence, frame.Width, frame.Height, frame.Pixels);
            DeliverFrameToSubscribers(frame);
        }

        DrainChannelEventsOutsideLocks();

        if (Interlocked.Exchange(ref _loginCompletedPending, 0) != 0)
        {
            OnLoginCompletedInternal();
        }
    }

    private void DrainChannelEventsOutsideLocks()
    {
        DrainGfxCapsEventsOutsideLocks();
        _dispChannel?.DrainPendingEventsOutsideLocks();
        _cliprdrChannel?.DrainPendingEventsOutsideLocks();
        _rdpsndChannel?.DrainPendingEventsOutsideLocks();
        _audinChannel?.DrainPendingEventsOutsideLocks();
    }

    private void DrainGfxCapsEventsOutsideLocks()
    {
        while (true)
        {
            (uint Version, bool IsConfirm) item;
            lock (_gfxEventGate)
            {
                if (_pendingGfxCapsEvents.Count == 0)
                    break;
                item = _pendingGfxCapsEvents.Dequeue();
            }

            bool localScale = _options.EnhancedMode && item.Version == RdpgfxCapVersions.V81;
            if (localScale != _lastDispatchedLocalDesktopScale)
            {
                _lastDispatchedLocalDesktopScale = localScale;
                RaiseEventSafely(DesktopScaleModeChanged);
            }

            if (item.IsConfirm)
                RaiseEventSafely(GfxCapsConfirmed, item.Version);
        }
    }

    /// <summary>
    /// Internal test seam executing the real steady-state 3-loop runtime (<c>Inbound</c> + <c>Outbound</c> + <c>Dispatcher</c>)
    /// and <see cref="Disconnected"/> event emission against an in-memory duplex stream without opening a VMMS socket.
    /// </summary>
    internal async Task<HvRdpDisconnectInfo> RunSteadyStateForTestingAsync(
        Stream serverToClientStream,
        Stream clientToServerStream,
        ushort userChannelId,
        ushort ioChannelId,
        ushort messageChannelId,
        uint shareId,
        ReadOnlyMemory<ushort> staticChannelIds,
        IRdpSecurityLayer? securityLayer = null)
    {
        HvRdpDisconnectInfo disconnectInfo;
        await using var transport = new VmConnectTransport(serverToClientStream, clientToServerStream);
        _activeTransport = transport;
        _activeUserChannelId = userChannelId;
        _activeIoChannelId = ioChannelId;
        _activeMessageChannelId = messageChannelId;
        Volatile.Write(ref _activeShareId, shareId);
        _activeSecurityLayer = securityLayer;

        var staticMux = _staticMux ?? new StaticChannelMux(EnqueueRawStaticChannelWrite, _options.PacketTap);
        staticMux.BindServerChannelIds(staticChannelIds.Span);

        using var runtimeCts = CancellationTokenSource.CreateLinkedTokenSource(_stopCts.Token);
        var recvState = new TransportReadBuffer();
        var autoDetect = new RdpAutoDetect(SetAutoDetectMetricsInternal);

        ApplyInputCapabilities(0x01BD);
        OnConnectedInternal(new HvRdpConnectedInfo(
            EnhancedMode: _options.EnhancedMode,
            SupportsUnicodeInput: _options.EnhancedMode,
            SupportsRelativePointer: _options.EnhancedMode,
            SelectedProtocol: RdpNegotiationProtocols.ProtocolHybrid));

        try
        {
            await RunActiveConnectionAsync(transport, recvState, staticMux, autoDetect,
                userChannelId, ioChannelId, messageChannelId, shareId, securityLayer, runtimeCts).ConfigureAwait(false);

            bool callerCancelled = _stopCts.IsCancellationRequested || Volatile.Read(ref _disposed) != 0;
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
        catch (OperationCanceledException) when (_stopCts.IsCancellationRequested || Volatile.Read(ref _disposed) != 0)
        {
            disconnectInfo = new HvRdpDisconnectInfo(
                HvRdpErrorCode.Cancelled,
                Volatile.Read(ref _lastServerErrorInfo),
                null,
                CancelledByCaller: true);
        }
        finally
        {
            Volatile.Write(ref _connected, 0);
            Volatile.Write(ref _displayReady, 0);
            if (CurrentGraphics is { IsHardwareD3D11: true }) await GetGraphicsWorker();
            try { staticMux.DisconnectAll(); } catch { }
            try { DrainPendingCallbacksOutsideLocks(); } catch { }
            _activeTransport = null;
        }

        disconnectInfo = ClassifyDisconnect(disconnectInfo);
        RaiseEventSafely(Disconnected, disconnectInfo);
        return disconnectInfo;
    }

    internal sealed class FastPathUpdateBridge(HvRdpSession owner) : IFastPathUpdateSink
    {
        public void OnPointerHidden()
        {
            owner._compositor.SetCursorShape([], 0, 0, 0, 0, out bool changed);
            if (changed)
                owner.SignalDispatcher();
        }

        private readonly NsCodecDecoder _nsc = new();
        private readonly RemoteFxDecoder _rfx = new();
        private readonly RleBitmapDecoder _rle = new();
        private readonly PlanarDecoder _planar = new();
        private readonly Region16 _rfxInvalid = new();
        private byte[] _decodeScratch = [];

        public void OnPointerDefault()
        {
            // Handled via OnPointerShape(DefaultSystemArrow) right after OnPointerDefault in FastPathCodec.
        }

        public void OnPointerPosition(int x, int y)
        {
            if (owner._compositor.SetCursorPosition(x, y))
                owner.SignalDispatcher();
        }

        public void OnPointerShape(DecodedPointerImage image)
        {
            if (owner._compositor.SetCursorShape(image.BgraPixels, image.Width, image.Height, image.HotX, image.HotY, out bool changed) && changed)
                owner.SignalDispatcher();
        }

        private bool _inFrame, _surfaceUpdated;

        public void OnSurfaceBatchEnd()
        {
            if (!_inFrame && _surfaceUpdated)
            {
                _surfaceUpdated = false;
                owner.SignalDispatcher();
            }
        }

        internal void ResetFrame()
        {
            _inFrame = _surfaceUpdated = false;
            owner._compositor.SetSurfaceFrameOpen(false);
        }

        public void OnSurfaceFrameMarker(bool isBegin, uint frameId)
        {
            _inFrame = isBegin;
            owner._compositor.SetSurfaceFrameOpen(isBegin);
            if (!isBegin)
            {
                _surfaceUpdated = false;
                uint shareId = Volatile.Read(ref owner._activeShareId);
                ushort userCh = owner._activeUserChannelId;
                ushort ioCh = owner._activeIoChannelId;
                if (shareId != 0 && userCh != 0 && ioCh != 0)
                {
                    byte[] ackPayload = RdpActivationAndPdu.BuildSurfaceFrameAcknowledgeMcsPayload(
                        shareId,
                        userCh,
                        frameId,
                        securityLayer: null);
                    owner.EnqueueRawStaticChannelWrite(ioCh, ackPayload);
                }
                owner.SignalDispatcher();
            }
        }

        public void OnSurfaceBits(in SurfaceBitsCommand command)
        {
            int deskW = owner._classicWidth, deskH = owner._classicHeight;
            if (deskW <= 0 || deskH <= 0)
                return;

            int w = command.DestRight - command.DestLeft;
            int h = command.DestBottom - command.DestTop;
            if (w <= 0 || h <= 0 || command.Width <= 0 || command.Height <= 0)
                return;

            if (command.CodecId == 0 && command.BitsPerPixel == 8)
                throw IndexedColorUnsupported();

            if (command.CodecId == 0 && command.BitsPerPixel is 32 or 24 or 16 or 15)
            {
                if (command.Width >= w && command.Height >= h)
                {
                    _surfaceUpdated |= BlitUncompressedSubRectToCompositor(
                        command.DestLeft,
                        command.DestTop,
                        w,
                        h,
                        command.Width,
                        command.Height,
                        command.BitsPerPixel,
                        command.BitmapData.Span);
                }
                return;
            }

            if (command.CodecId == RdpActivationAndPdu.CodecIdNsCodec)
            {
                if (!EnsureScratch(command.Width, command.Height, out int stride))
                    return;

                if (_nsc.TryDecompress(
                    command.BitmapData.Span,
                    command.Width,
                    command.Height,
                    _decodeScratch,
                    stride,
                    0,
                    0,
                    command.Width,
                    command.Height,
                    dstHasAlpha: false,
                    flipVertical: true))
                {
                    var destRect = new HvRdpRect(command.DestLeft, command.DestTop, command.DestLeft + Math.Min(w, command.Width), command.DestTop + Math.Min(h, command.Height));
                    _surfaceUpdated |= owner._compositor.SubmitSubRectBgra32(deskW, deskH, destRect, _decodeScratch, stride, destRect.Height, bottomUp: false);
                }
                return;
            }

            if (command.CodecId is RdpActivationAndPdu.CodecIdRemoteFx or RdpActivationAndPdu.CodecIdImageRemoteFx)
            {
                int boxW = Math.Max(w, command.Width);
                int boxH = Math.Max(h, command.Height);
                int alignedW = (boxW + 63) & ~63;
                int alignedH = (boxH + 63) & ~63;
                if (!EnsureScratch(alignedW, alignedH, out int stride))
                    return;

                if (_rfx.TryDecode(
                    command.BitmapData.Span,
                    _decodeScratch,
                    stride,
                    dstHasAlpha: false,
                    alignedW,
                    alignedH,
                    destLeft: 0,
                    destTop: 0,
                    _rfxInvalid))
                {
                    ReadOnlySpan<HvRdpRect> rects = _rfxInvalid.Rectangles;
                    for (int i = 0; i < rects.Length; i++)
                    {
                        HvRdpRect r = rects[i];
                        int rx = r.Left;
                        int ry = r.Top;
                        if (rx < 0 || ry < 0 || r.Right > w || r.Bottom > h)
                        {
                            if (!CheckedRect.TryClamp(rx, ry, r.Right, r.Bottom, w, h, out r))
                                continue;
                            rx = r.Left;
                            ry = r.Top;
                        }

                        var deskRect = new HvRdpRect(command.DestLeft + rx, command.DestTop + ry, command.DestLeft + r.Right, command.DestTop + r.Bottom);
                        ReadOnlySpan<byte> subSlice = _decodeScratch.AsSpan(ry * stride + rx * 4);
                        _surfaceUpdated |= owner._compositor.SubmitSubRectBgra32(deskW, deskH, deskRect, subSlice, stride, r.Height, bottomUp: false);
                    }
                }
            }
        }

        public void OnLegacyBitmapUpdate(ReadOnlySpan<LegacyBitmapRectUpdate> rectangles)
        {
            int deskW = owner._classicWidth, deskH = owner._classicHeight;
            if (deskW <= 0 || deskH <= 0)
                return;

            bool any = false;
            for (int i = 0; i < rectangles.Length; i++)
            {
                ref readonly LegacyBitmapRectUpdate r = ref rectangles[i];
                int w = r.DestRight - r.DestLeft;
                int h = r.DestBottom - r.DestTop;
                if (w <= 0 || h <= 0 || r.Width <= 0 || r.Height <= 0)
                    continue;

                if (r.BitsPerPixel == 8) throw IndexedColorUnsupported();
                if (!r.IsCompressed)
                {
                    if (BlitUncompressedSubRectToCompositor(r.DestLeft, r.DestTop, w, h, r.Width, r.Height, r.BitsPerPixel, r.BitmapData.Span))
                        any = true;
                }
                else if (r.BitsPerPixel == 32)
                {
                    // MS-RDPBCGR §2.2.9.1.1.3.1.2.2: 32-bpp compressed TS_BITMAP_DATA uses RDP 6.0 Planar (bottom-up).
                    if (!EnsureScratch(r.Width, r.Height, out int stride))
                        continue;

                    if (_planar.TryDecompress(
                        r.BitmapData.Span,
                        r.Width,
                        r.Height,
                        _decodeScratch,
                        stride,
                        0,
                        0,
                        r.Width,
                        r.Height,
                        dstHasAlpha: false,
                        flipVertical: true))
                    {
                        var destRect = new HvRdpRect(r.DestLeft, r.DestTop, r.DestLeft + Math.Min(w, r.Width), r.DestTop + Math.Min(h, r.Height));
                        if (owner._compositor.SubmitSubRectBgra32(deskW, deskH, destRect, _decodeScratch, stride, destRect.Height, bottomUp: false))
                            any = true;
                    }
                }
                else if (r.BitsPerPixel is 15 or 16 or 24)
                {
                    if (!EnsureScratch(r.Width, r.Height, out int stride))
                        continue;

                    if (_rle.TryDecompressToBgra32(
                        r.BitmapData.Span,
                        r.Width,
                        r.Height,
                        r.BitsPerPixel,
                        _decodeScratch,
                        stride,
                        0,
                        0,
                        r.Width,
                        r.Height,
                        flipVertical: true))
                    {
                        var destRect = new HvRdpRect(r.DestLeft, r.DestTop, r.DestLeft + Math.Min(w, r.Width), r.DestTop + Math.Min(h, r.Height));
                        if (owner._compositor.SubmitSubRectBgra32(deskW, deskH, destRect, _decodeScratch, stride, destRect.Height, bottomUp: false))
                            any = true;
                    }
                }
            }

            if (any)
                owner.SignalDispatcher();
        }

        private bool EnsureScratch(int width, int height, out int stride)
        {
            if (!CheckedRect.TryValidateSurface(width, height, HvRdpLimits.MaxFrameBufferBytes, out stride, out int totalBytes))
                return false;

            if (_decodeScratch.Length < totalBytes)
                _decodeScratch = new byte[totalBytes];
            return true;
        }

        private bool BlitUncompressedSubRectToCompositor(
            int destLeft,
            int destTop,
            int paintWidth,
            int paintHeight,
            int bitmapWidth,
            int bitmapHeight,
            int bpp,
            ReadOnlySpan<byte> srcData)
        {
            int deskW = owner._classicWidth, deskH = owner._classicHeight;
            if (paintWidth > bitmapWidth || paintHeight > bitmapHeight || deskW <= 0 || deskH <= 0)
                return false;

            var rect = new HvRdpRect(destLeft, destTop, destLeft + paintWidth, destTop + paintHeight);
            if (bpp == 32)
                return owner._compositor.SubmitSubRectBgra32(deskW, deskH, rect, srcData,
                    bitmapWidth * 4, bitmapHeight, bottomUp: true);

            if (bpp is not (15 or 16 or 24) || !EnsureScratch(bitmapWidth, bitmapHeight, out int stride))
                return false;

            return RleBitmapDecoder.TryConvertUncompressedToBgra32(srcData, bitmapWidth, bitmapHeight, bpp,
                    _decodeScratch, stride, 0, 0, paintWidth, paintHeight, flipVertical: true)
                && owner._compositor.SubmitSubRectBgra32(deskW, deskH, rect, _decodeScratch,
                    stride, paintHeight, bottomUp: false);
        }

        private static HvRdpProtocolException IndexedColorUnsupported()
            => new(HvRdpErrorCode.CodecError, "Indexed bitmap requires a negotiated color palette.");
    }

    internal sealed class TransportReadBuffer
    {
        private byte[] _buffer = new byte[65536];
        private int _filled;
        private int _consumed;

        public int UnreadByteCount => _filled - _consumed;

        public void EnsureNoUnreadBytesBeforeTlsUpgrade()
        {
            int unread = _filled - _consumed;
            if (unread != 0)
            {
                throw new HvRdpProtocolException(
                    HvRdpErrorCode.ProtocolViolation,
                    $"Cannot upgrade inner transport to TLS with {unread} unconsumed pre-read bytes after X.224 Connection Confirm.");
            }
        }

        public async Task<ReadOnlyMemory<byte>> ReadNextPduAsync(
            VmConnectTransport transport,
            bool expectTpktOnly,
            CancellationToken cancellationToken)
        {
            var (hdr, frame) = await ReadNextFramedPduAsync(transport, cancellationToken).ConfigureAwait(false);
            if (expectTpktOnly && hdr.Kind != FramedPduKind.Tpkt)
            {
                throw new HvRdpProtocolException(
                    HvRdpErrorCode.ProtocolViolation,
                    "Expected X.224/MCS TPKT PDU during handshake, but received FastPath frame.");
            }
            return frame;
        }

        public async Task<(FramedPduHeader Header, ReadOnlyMemory<byte> Frame)> ReadNextFramedPduAsync(
            VmConnectTransport transport,
            CancellationToken cancellationToken)
        {
            var (hdr, frame) = await TryReadNextFramedPduOrEofAsync(transport, cancellationToken).ConfigureAwait(false);
            if (frame.IsEmpty)
            {
                throw new HvRdpProtocolException(
                    HvRdpErrorCode.ProtocolViolation,
                    "VMMS closed connection unexpectedly before completing RDP PDU.");
            }
            return (hdr, frame);
        }

        public async Task<(FramedPduHeader Header, ReadOnlyMemory<byte> Frame)> TryReadNextFramedPduOrEofAsync(
            VmConnectTransport transport,
            CancellationToken cancellationToken)
        {
            while (true)
            {
                int available = _filled - _consumed;
                if (available > 0)
                {
                    ReadOnlySpan<byte> window = _buffer.AsSpan(_consumed, available);
                    if (TpktFastPathFramer.TryInspectFrame(window, out FramedPduHeader hdr, out HvRdpErrorCode err, out string? msg))
                    {
                        ReadOnlyMemory<byte> slice = _buffer.AsMemory(_consumed, hdr.TotalLength);
                        _consumed += hdr.TotalLength;
                        if (_consumed == _filled)
                        {
                            _consumed = 0;
                            _filled = 0;
                        }
                        return (hdr, slice);
                    }

                    if (err != HvRdpErrorCode.None)
                        throw new HvRdpProtocolException(err, msg ?? "Malformed inbound PDU frame.");
                }

                CompactOrGrow();

                int read = await transport.ReadAsync(_buffer.AsMemory(_filled), cancellationToken).ConfigureAwait(false);
                if (read <= 0)
                {
                    if (_filled - _consumed == 0)
                        return (default, ReadOnlyMemory<byte>.Empty);

                    throw new HvRdpProtocolException(
                        HvRdpErrorCode.ProtocolViolation,
                        "Connection closed mid-PDU with trailing partial bytes.");
                }

                _filled += read;
            }
        }

        private void CompactOrGrow()
        {
            int available = _filled - _consumed;
            if (_consumed > 0 && (_buffer.Length - _filled < 16384))
            {
                if (available > 0)
                    _buffer.AsSpan(_consumed, available).CopyTo(_buffer);
                _filled = available;
                _consumed = 0;
            }

            if (_buffer.Length - _filled < 16384)
            {
                if (_buffer.Length >= HvRdpLimits.MaxPduBytes + 65536)
                {
                    throw new HvRdpProtocolException(
                        HvRdpErrorCode.QuotaExceeded,
                        $"Inbound receive buffer exceeded {HvRdpLimits.MaxPduBytes} bytes without completing a PDU.");
                }

                int nextCap = Math.Min(HvRdpLimits.MaxPduBytes + 65536, _buffer.Length * 2);
                byte[] next = new byte[nextCap];
                if (available > 0)
                    _buffer.AsSpan(_consumed, available).CopyTo(next);
                _buffer = next;
                _filled = available;
                _consumed = 0;
            }
        }
    }
}

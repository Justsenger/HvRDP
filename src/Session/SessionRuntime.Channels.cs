using HvRDP.Channels;
using HvRDP.Graphics;
using HvRDP.Codecs;
using HvRDP.Protocol;
using HvRDP.Transport;

namespace HvRDP;

internal sealed partial class SessionRuntime : IAsyncDisposable
{
    private sealed class NullGpuSubscription : IDisposable, IHvRdpGpuFrameReader
    {
        public HvRdpGpuFrame? TakeLatest() => null;
        public ulong RequestCpu() => 0;
        public void Dispose() { }
    }

    internal GfxSurfacePipeline? CurrentGraphics => Volatile.Read(ref _gfxPipeline);

    /// <summary>First negative HRESULT returned by the hardware video decoder, or <see langword="null"/> when none occurred.</summary>
    public int? FirstVideoDecodeHResult => Volatile.Read(ref _firstVideoError) is < 0 and var hr ? hr : null;

    // Display control is also used by peers that never open a graphics channel.
    // Let a GPU subscriber or the first graphics channel request create the device.
    private sealed class GraphicsListener(SessionRuntime session, ConnectionRun run) : ISingleInstanceChannel
    {
        private RdpgfxChannel? _channel;
        public string ChannelName => RdpgfxChannel.DvcChannelName;

        public IDynamicChannelInstance? AcceptChannel(uint dynamicChannelId, Action<ReadOnlySpan<byte>> sendCallback)
        {
            var gfx = session.EnsureGfxPipeline();
            if (gfx is null) return null;
            var channel = _channel ??= new RdpgfxChannel(
                gfx, run.Quality, session.OnGfxCapsUpdatedInternal);
            return channel.AcceptChannel(dynamicChannelId, sendCallback);
        }
    }

    private void InitializeEndpoints()
    {
        if (!_options.EnhancedMode) return;
        _dispChannel = new(SignalDispatcher, OnResizeRejectedInternal,
            () => (NegotiatedGfxVersion, CurrentGraphics?.ActiveHevc == true, _desktop.BudgetLimited));
        if (_options.RedirectClipboard)
            _cliprdrChannel = new(_run.Channels, SignalDispatcher, InjectPasteCtrlV, _options.RedirectFileClipboard);
        if (_options.RedirectAudioOutput)
            _rdpsndChannel = new(_run.Channels, SignalDispatcher);
        if (_options.RedirectAudioInput)
            _audinChannel = new(SignalDispatcher);
        AttachEndpointsInternal(_cliprdrChannel, _rdpsndChannel, _audinChannel);
    }

    private void BindChannels(ConnectionRun run)
    {
        if (!_options.EnhancedMode)
        {
            run.RegisterFrameBuffer(_compositor, SignalDispatcher, ReportBackgroundFatalError);
            return;
        }
        run.Dynamic.RegisterListener(new GraphicsListener(this, run));
        run.Dynamic.RegisterListener(_dispChannel!);
        if (_cliprdrChannel is not null)
        {
            _cliprdrChannel.Bind(run.Channels, run.Lifetime.Token);
            run.Channels.Register(_cliprdrChannel);
        }
        if (_rdpsndChannel is not null)
        {
            _rdpsndChannel.Bind(run.Channels);
            run.Channels.Register(new RdpdrAudioGateChannel(run.Channels));
            run.Channels.Register(_rdpsndChannel);
            run.Dynamic.RegisterListener(_rdpsndChannel);
        }
        if (_audinChannel is not null) run.Dynamic.RegisterListener(_audinChannel);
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
        _desktop.Present(width, height);
    }

    internal void OnGfxCapsUpdatedInternal(uint version, bool isConfirm)
    {
        bool localScale = _options.EnhancedMode && version == RdpgfxCapVersions.V81;
        Volatile.Write(ref _run.GraphicsVersion, version);
        Volatile.Write(ref _run.LocalScale, localScale ? 1 : 0);

        lock (_run.CapsEvents)
        {
            _run.CapsEvents.Enqueue((version, isConfirm));
        }

        SignalDispatcher();
    }

    private void SyncGpuToCpuIfNeeded()
    {
        _ = Volatile.Read(ref _gfxPipeline)?.SyncGpuToCpuIfNeeded((ulong)Environment.TickCount64);
    }

    private void SignalSessionStopCore()
    {
        _run.Abort();
        SignalDispatcher();
    }

    private void NotifyCursorStateChangedCore()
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
        => _options.EnhancedMode && channelId != 0 && channelId == _run.Dynamic.StaticChannelId &&
            (CurrentGraphics?.IsHardwareD3D11 ?? !_options.ForceSoftwareRendering)
            ? GetGraphicsWorker()
            : null;

    private async ValueTask DisposeRuntimeResourcesCoreAsync()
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

    private IDisposable SubscribeGpuFramesCore(Action onGpuFrameAvailable, out IHvRdpGpuFrameReader reader)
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
}

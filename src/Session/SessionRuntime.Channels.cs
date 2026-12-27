using HvRDP.Channels;
using HvRDP.Graphics;
using HvRDP.Transport;

namespace HvRDP;

internal sealed partial class SessionRuntime
{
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
            var gfx = session.Graphics.EnsurePipeline();
            if (gfx is null) return null;
            var channel = _channel ??= new RdpgfxChannel(
                gfx, run.Quality, session.OnGfxCapsUpdatedInternal,
                session._dispChannel is { } disp ? disp.OnGraphicsReset : null,
                session);
            return channel.AcceptChannel(dynamicChannelId, sendCallback);
        }
    }

    private void InitializeEndpoints()
    {
        if (!_options.EnhancedMode) return;
        _dispChannel = new(
            SignalDispatcher,
            error =>
            {
                EmitDiagnostic(
                    HvRdpDiagnosticKind.DisplayResizeRejected,
                    HvRdpDiagnosticSeverity.Warning,
                    state: error,
                    value: ((long)Volatile.Read(ref _desktop.Width) << 32) | (uint)Volatile.Read(ref _desktop.Height));
                EventDispatch.Raise(ResizeRejected, error);
            },
            () => (NegotiatedGfxVersion, Graphics.Current?.ActiveHevc == true, _desktop.BudgetLimited));
        if (_options.RedirectClipboard)
            _cliprdrChannel = new(_run.Channels, SignalDispatcher, InjectPasteCtrlV, _options.RedirectFileClipboard,
                _dispChannel.OnInteractiveDesktopReady, this);
        if (_options.RedirectAudioOutput)
            _rdpsndChannel = new(_run.Channels, SignalDispatcher);
        if (_options.RedirectAudioInput)
            _audinChannel = new(SignalDispatcher);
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

    private void SignalSessionStopCore()
    {
        _run.Abort();
        SignalDispatcher();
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
}

using System.Runtime.CompilerServices;
using HvRDP.Codecs;
using HvRDP.Graphics;
using HvRDP.Memory;

namespace HvRDP;

// The subscriber and device outlive individual connections. The worker is joined
// only after the active reader and dispatcher have both stopped.
internal sealed class SessionGraphics(HvRdpSessionOptions options, FrameCompositor compositor,
    Action signalDispatcher, Action<uint> recordCodecMask, Action<int, int> present,
    IHvRdpDiagnosticSink? diagnostics = null) : IAsyncDisposable
{
    private readonly object _gate = new();
    private GfxSurfacePipeline? _pipeline;
    private GraphicsReceiveThread? _worker;
    private int _stopping;
    private int _needsWorker;

    // Hardware can be suspended before channel teardown and remain offline
    // across multiple connections. Its worker still owns cleanup and probes.
    internal bool NeedsWorker => Volatile.Read(ref _needsWorker) != 0;

    private sealed class NullGpuSubscription : IDisposable, IHvRdpGpuFrameReader
    {
        public HvRdpGpuFrame? TakeLatest() => null;
        public ulong RequestCpu() => 0;
        public void Dispose() { }
    }

    internal GfxSurfacePipeline? Current => Volatile.Read(ref _pipeline);

    internal void StopAcceptingSubscriptions() => Volatile.Write(ref _stopping, 1);

    internal GfxSurfacePipeline? EnsurePipeline(Func<long>? nowMs = null)
    {
        if (!options.EnhancedMode || Volatile.Read(ref _stopping) != 0)
            return null;

        GfxSurfacePipeline? existing = Volatile.Read(ref _pipeline);
        if (existing is not null)
            return existing;

        lock (_gate)
        {
            if (Volatile.Read(ref _stopping) != 0)
                return null;
            if (_pipeline is not null)
                return _pipeline;

            var created = new GfxSurfacePipeline(
                compositor,
                signalDispatcher,
                recordCodecMask,
                present,
                softwareCodecs: new GfxSoftwareCodecProvider(),
                forceSoftwareRendering: options.ForceSoftwareRendering,
                forceDisableH264: options.ForceDisableH264,
                forceDisableHevc: options.ForceDisableHevc,
                diagnostics: diagnostics,
                nowMs: nowMs,
                preferredAdapterLuid: options.PreferredAdapterLuid);

            if (created.IsHardwareD3D11) Volatile.Write(ref _needsWorker, 1);
            Volatile.Write(ref _pipeline, created);
            return created;
        }
    }

    internal void SyncGpuToCpuIfNeeded()
    {
        _ = Volatile.Read(ref _pipeline)?.SyncGpuToCpuIfNeeded((ulong)Environment.TickCount64);
    }

    internal async ValueTask<int> PollAsync()
    {
        // Use one snapshot. A newly published pipeline must not accidentally be
        // polled on this thread between the hardware check and the resize gate.
        var gfx = Current;
        return gfx is not null && NeedsWorker
            ? await GetWorker().InvokeAsync(gfx.PollDispatcher).ConfigureAwait(false)
            : gfx?.GetResizeGateWaitTimeoutMs((ulong)Environment.TickCount64) ?? Timeout.Infinite;
    }

    internal GraphicsReceiveThread GetWorker()
    {
        lock (_gate)
        {
            Volatile.Write(ref _needsWorker, 1);
            return _worker ??= new GraphicsReceiveThread();
        }
    }

    internal GraphicsReceiveThread? ReceiverFor(ushort channelId, ushort dynamicChannel)
        => options.EnhancedMode && channelId != 0 && channelId == dynamicChannel &&
            (Current?.IsHardwareD3D11 ?? !options.ForceSoftwareRendering) ? GetWorker() : null;

    public async ValueTask DisposeAsync()
    {
        StopAcceptingSubscriptions();
        GfxSurfacePipeline? gfx;
        lock (_gate)
        {
            gfx = _pipeline;
            _pipeline = null;
        }
        try
        {
            if (gfx is not null && NeedsWorker)
            {
                await GetWorker();
                gfx.Dispose();
            }
            else
            {
                gfx?.Dispose();
            }
        }
        finally
        {
            _ = await JoinAndClearWorkerAsync().ConfigureAwait(false);
        }
    }

    internal bool HadWorker => Volatile.Read(ref _hadWorker) != 0;
    private int _hadWorker;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private async Task<bool> JoinAndClearWorkerAsync()
    {
        GraphicsReceiveThread? receiver;
        lock (_gate)
        {
            receiver = _worker;
            _worker = null;
            Volatile.Write(ref _needsWorker, 0);
        }
        if (receiver is null)
            return false;
        await receiver.DisposeAsync().ConfigureAwait(false);
        receiver = null;
        Volatile.Write(ref _hadWorker, 1);
        return true;
    }

    internal IDisposable SubscribeGpuFrames(Action onGpuFrameAvailable, out IHvRdpGpuFrameReader reader)
    {
        GfxSurfacePipeline? gfx = EnsurePipeline();
        if (gfx is not null)
            return gfx.SubscribeGpuFrames(onGpuFrameAvailable, out reader);

        var sub = new NullGpuSubscription();
        reader = sub;
        return sub;
    }

    internal IDisposable SubscribeDirectGpuFrames(Action onGpuFrameAvailable, out IHvRdpDirectGpuFrameReader reader)
    {
        if (EnsurePipeline() is { } gfx)
            return gfx.SubscribeDirectGpuFrames(onGpuFrameAvailable, out reader);
        reader = FramePublisher.InactiveDirectReader;
        return reader;
    }

    internal static int DeviceFailureStatus(Exception error, GfxSurfacePipeline gfx)
    {
        int first = gfx.FirstDeviceLoss;
        if (first != 0) return first;
        if (error.InnerException is DxgiVideoMftDecoder.VideoDecodeFailure { Status: int hr }
            && GfxSurfacePipeline.IsDeviceLoss(hr)) return hr;
        return GfxSurfacePipeline.IsDeviceLoss(error.HResult) ? error.HResult : gfx.DeviceStatus;
    }
}

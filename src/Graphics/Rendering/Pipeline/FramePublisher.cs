using HvRDP.Memory;

namespace HvRDP.Graphics;

internal sealed unsafe partial class FramePublisher
{
    private readonly FrameCompositor _compositor;
    private readonly Action _signalDispatcher;
    private readonly Action<int, int>? _onGpuOutputDimensionsReady;
    private readonly SharedTexturePool _pool;
    private long _syncedCpuSeq;

    private bool _awaitingFullResizeFrame;
    private bool _resizeDeferredPending;
    private ulong _resizeGateStartMs;
    private bool _disposed;

    private readonly object _lock;
    private readonly SurfaceStore _store;
    private readonly D3D11Backend _backend;

    internal FramePublisher(object gate, SurfaceStore store, D3D11Backend backend, FrameCompositor compositor,
        Action signalDispatcher, Action<int, int>? onGpuOutputDimensionsReady)
    {
        _lock = gate;
        _store = store;
        _backend = backend;
        backend.TextureWriting = BeforeTextureWrite;
        _pool = new SharedTexturePool(backend.AdapterLuid);
        _compositor = compositor;
        _signalDispatcher = signalDispatcher;
        _onGpuOutputDimensionsReady = onGpuOutputDimensionsReady;
    }

    internal void BeginResize(ulong nowMs, uint decoded)
    {
        ClearDirectLocked();
        _awaitingFullResizeFrame = _pool.CurrentSequence > 0 || decoded > 0;
        _resizeDeferredPending = false;
        if (_awaitingFullResizeFrame) _resizeGateStartMs = nowMs;
    }

    internal void OnFirstMapping(ulong nowMs)
    {
        if (_awaitingFullResizeFrame && !_resizeDeferredPending)
            _resizeGateStartMs = nowMs;
    }

    internal void DropPending()
    {
        ClearDirectLocked();
        _pool.DiscardPendingFrame();
        _awaitingFullResizeFrame = _resizeDeferredPending = false;
    }

    internal void ResetConnection(bool keepLastFrame)
    {
        _resizeGateStartMs = 0;
        if (!keepLastFrame) _pool.DiscardPendingFrame();
        _syncedCpuSeq = _pool.CurrentSequence;
    }

    internal void ResetDevice(long luid) => _pool.ResetDevice(luid);
    internal void UseCpu()
    {
        ClearDirectLocked();
        _pool.RequestCpuFallback();
    }

    internal void Dispose()
    {
        _disposed = true;
        ClearDirectLocked();
        _directReaders.Clear();
        DirectCallbacks = [];
        _pool.Dispose();
    }

    internal void Notify(Action[]? callbacks, bool wakeCpu, (int W, int H)? dimensions)
    {
        if (dimensions is { } size) _onGpuOutputDimensionsReady?.Invoke(size.W, size.H);
        if (wakeCpu) _signalDispatcher();
        if (callbacks is not null) InvokeCallbacksSafely(callbacks);
    }

    internal bool IsResizeGateActive
    {
        get { lock (_lock) return _awaitingFullResizeFrame; }
    }

    internal bool IsResizeDeferredPending
    {
        get { lock (_lock) return _resizeDeferredPending; }
    }

    internal ulong ResizeGateStartMs
    {
        get { lock (_lock) return _resizeGateStartMs; }
    }

    public IDisposable SubscribeGpuFrames(Action onGpuFrameAvailable, out IHvRdpGpuFrameReader reader)
    {
        ArgumentNullException.ThrowIfNull(onGpuFrameAvailable);
        if (!_backend.IsHardwareD3D11)
        {
            var noop = new UnsupportedGpuSubscription();
            reader = noop;
            return noop;
        }

        var sub = new GpuFrameSubscription(this, onGpuFrameAvailable);
        bool notifyImmediate = false;
        (int W, int H)? gpuReadyDims = null;
        Action[]? pendingCallbacks = null;
        bool wakeCpu = false;

        lock (_lock)
        {
            if (_disposed)
            {
                var noop = new UnsupportedGpuSubscription();
                reader = noop;
                return noop;
            }

            _pool.OpenSubscriber(onGpuFrameAvailable);
            if (_store.HasMappedSurface)
            {
                PublishOutputLocked((ulong)Environment.TickCount64, out pendingCallbacks, out wakeCpu, out gpuReadyDims, forcePublish: true);
                notifyImmediate = _pool.IsReadyForTake;
            }
        }

        if (gpuReadyDims is { } size) _onGpuOutputDimensionsReady?.Invoke(size.W, size.H);
        if (wakeCpu) _signalDispatcher();
        if (pendingCallbacks is not null) InvokeCallbacksSafely(pendingCallbacks);
        else if (notifyImmediate)
        {
            try { onGpuFrameAvailable(); } catch { }
        }

        reader = sub;
        return sub;
    }

    private void UnsubscribeGpuSubscriber(Action callback)
    {
        lock (_lock)
        {
            bool closedAll = _pool.CloseSubscriber(callback);
            if (closedAll && _directReaders.Count != 0)
            {
                _pool.RetireUnusedSlots();
                CancelGpuRetry();
                return;
            }
            if (closedAll && _store.HasMappedSurface)
            {
                GfxSurface? s = _store.GetActiveMappingLocked();
                if (s is not null)
                {
                    s.FrameDirtyFull = true;
                    if (s.HasContent)
                        s.MarkGpuAhead(new HvRdpRect(0, 0, s.Width, s.Height));
                }
            }
        }
    }

    private ulong RequestCpuFromSubscriber(DirectSubscription? requester = null)
    {
        ulong newEpoch;
        bool wakeCpu = false;

        lock (_lock)
        {
            if (_disposed || requester?.Closed == true) return 0;
            var output = PublishedMappingLocked();
            ClearDirectLocked();
            CancelGpuRetry();
            (newEpoch, long seq) = _pool.RequestCpuFallback();
            if (!_awaitingFullResizeFrame && output is { HasContent: true } s)
            {
                if (FrameOpen && _directReaders.Count != 0)
                    s.FrameDirtyFull = true; // Wait for the complete frame before changing delivery.
                else if (SubmitMappedFrameLocked(s))
                {
                    _store.ClearMappedDirtyLocked(s);
                    _syncedCpuSeq = seq;
                    wakeCpu = true;
                }
            }
        }

        if (wakeCpu)
            _signalDispatcher();

        return newEpoch;
    }

    /// <summary>
    /// Returns the remaining timeout in milliseconds for an active post-<c>ResetGraphics</c> deferred frame gate,
    /// or <see cref="Timeout.Infinite"/> (<c>-1</c>) if no gate is waiting (flushing immediately if the 800ms deadline has elapsed).
    /// </summary>
    public int GetResizeGateWaitTimeoutMs(ulong nowMs)
    {
        Action[]? gpuCallbacks = null;
        bool wakeCpu = false;
        (int W, int H)? gpuDims = null;
        int waitMs = Timeout.Infinite;

        lock (_lock)
        {
            if (!_disposed && _awaitingFullResizeFrame && _resizeDeferredPending)
            {
                ulong elapsed = nowMs >= _resizeGateStartMs ? (nowMs - _resizeGateStartMs) : 0;
                if (elapsed < HvRdpLimits.ResizeGateTimeoutMs)
                {
                    int rem = (int)((ulong)HvRdpLimits.ResizeGateTimeoutMs - elapsed);
                    waitMs = rem > 0 ? rem : 1;
                }
                else
                {
                    _resizeDeferredPending = false;
                    PublishOutputLocked(nowMs, out gpuCallbacks, out wakeCpu, out gpuDims);
                }
            }
        }

        Notify(gpuCallbacks, wakeCpu, gpuDims);

        return waitMs;
    }

    private static void InvokeCallbacksSafely(Action[] callbacks)
    {
        for (int i = 0; i < callbacks.Length; i++)
        {
            try { callbacks[i](); } catch { }
        }
    }

    private sealed class UnsupportedGpuSubscription : IDisposable, IHvRdpGpuFrameReader
    {
        public HvRdpGpuFrame? TakeLatest() => null;
        public ulong RequestCpu() => 0;
        public void Dispose() { }
    }

    private sealed class GpuFrameSubscription(FramePublisher owner, Action callback) : IDisposable, IHvRdpGpuFrameReader
    {
        private int _disposed;

        public HvRdpGpuFrame? TakeLatest()
            => Volatile.Read(ref _disposed) == 0 ? owner._pool.TakeLatest() : null;

        public ulong RequestCpu()
            => Volatile.Read(ref _disposed) == 0 ? owner.RequestCpuFromSubscriber() : 0;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                owner.UnsubscribeGpuSubscriber(callback);
        }
    }
}

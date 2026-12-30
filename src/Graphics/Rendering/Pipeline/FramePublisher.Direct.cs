using static HvRDP.Graphics.D3D11ComInterop;

namespace HvRDP.Graphics;

internal sealed unsafe partial class FramePublisher
{
    // The source is the live mapping. Never expose a partially decoded frame.
    // Each reader tracks its own unread updates, including coalesced refinements.
    internal bool FrameOpen { get; set; }
    private readonly List<DirectSubscription> _directReaders = [];
    internal Action[] DirectCallbacks { get; private set; } = [];
    private GfxSurface? _directSource;
    private int _directWidth, _directHeight;
    private bool _directReplay, _directRenotify;
    private bool _directSourceMutated, _directWasUnscaled;

    private void BeforeTextureWrite(GfxSurface surface)
    {
        if (ReferenceEquals(surface, _directSource)) _directSourceMutated = true;
    }

    // Clearing published damage can change which RemoteApp window looks active.
    // Use the published output for replay and capture while it remains mapped.
    private GfxSurface? PublishedMappingLocked() =>
        _directSource is { } s && _store.Mappings.Contains(s) ? s : _store.GetActiveMappingLocked();

    internal static IHvRdpDirectGpuFrameReader InactiveDirectReader { get; } = new DirectSubscription(null, static () => { });

    public IDisposable SubscribeDirectGpuFrames(Action onGpuFrameAvailable, out IHvRdpDirectGpuFrameReader reader)
    {
        ArgumentNullException.ThrowIfNull(onGpuFrameAvailable);
        Action[]? callbacks = null;
        bool wake = false;
        (int W, int H)? dims = null;
        lock (_lock)
        {
            // Retain subscriptions made during device recovery. Permanent software
            // sessions return an inert reader just like the shared frame API.
            if (_disposed || (!_backend.IsHardwareD3D11 && _backend.DeviceLossCount == 0))
                return reader = InactiveDirectReader;

            var sub = new DirectSubscription(this, onGpuFrameAvailable);
            reader = sub;
            _directReaders.Add(sub);
            DirectCallbacks = [.. DirectCallbacks, onGpuFrameAvailable];
            _pool.OpenDirect();
            if (_backend.IsHardwareD3D11 && _store.HasMappedSurface)
            {
                if (FrameOpen) _directReplay = true;
                else if (!_awaitingFullResizeFrame && PublishedMappingLocked() is { HasContent: true } s &&
                    _pool.CurrentSequence != 0 && !_store.HasMappedChangesLocked(s))
                {
                    // Replay to this subscriber only. Existing shared slots stay untouched.
                    var (w, h) = _store.GetMappingSizeLocked(s);
                    RecordDirectLocked(s, w, h, _pool.CurrentSequence, false, sub);
                    callbacks = [onGpuFrameAvailable];
                }
                else PublishOutputLocked((ulong)Environment.TickCount64, out callbacks, out wake, out dims, forcePublish: true);
            }
        }
        Notify(callbacks, wake, dims);
        return reader;
    }

    private void ClearDirectLocked()
    {
        _directSourceMutated = true;
        _directSource = null;
        _directReplay = _directRenotify = false;
        foreach (var sub in _directReaders) sub.Pending = null;
    }

    private void RecordDirectLocked(GfxSurface s, int w, int h, long sequence, bool refinement, DirectSubscription? only = null)
    {
        _directSource = s;
        _directSourceMutated = false;
        _directWasUnscaled = _store.IsDirectMappingLocked(s, w, h);
        _directWidth = w;
        _directHeight = h;
        var info = new HvRdpDirectGpuFrameInfo(_backend.AdapterLuid, _backend.DeviceGeneration,
            _pool.CurrentEpoch, sequence, w, h, refinement);
        foreach (var sub in _directReaders)
        {
            if (only != null && only != sub) continue;
            sub.Pending = refinement && sub.Pending is { IsRefinement: false }
                ? info with { IsRefinement = false } : info;
        }
    }

    private void RemoveDirect(DirectSubscription reader)
    {
        lock (_lock)
        {
            if (!_directReaders.Remove(reader)) return;
            reader.Pending = null;
            DirectCallbacks = _directReaders.Select(static sub => sub.Callback).ToArray();
            if (_directReaders.Count != 0) return;
            var source = PublishedMappingLocked();
            ClearDirectLocked();
            _pool.GetDeliveryMode(0, 0, out bool shared, out _);
            if (!shared && source is { } s)
                s.FrameDirtyFull = true; // Seed the first CPU delta with the entire desktop.
        }
    }

    private bool TryGetDirectLocked(DirectSubscription sub, out HvRdpDirectGpuFrameInfo info)
    {
        info = default;
        if (_disposed || sub.Closed || !_backend.IsHardwareD3D11 || _awaitingFullResizeFrame ||
            sub.Pending is not { } latest || latest.DeviceGeneration != _backend.DeviceGeneration ||
            _directSource is not { HasContent: true } s) return false;
        // Only a one-to-one mapping can be sampled without re-rendering the canvas.
        if (FrameOpen && (_directSourceMutated || !_directWasUnscaled ||
            !_store.IsDirectMappingLocked(s, latest.Width, latest.Height)))
        {
            _directRenotify = true;
            return false;
        }
        if (!_store.Mappings.Contains(s) || (!FrameOpen && _store.HasMappedChangesLocked(s)) ||
            _store.GetMappingSizeLocked(s) != (latest.Width, latest.Height)) return false;
        info = latest;
        return true;
    }

    private bool CopyDirect(DirectSubscription sub, nint destination, long generation, out HvRdpDirectGpuFrameInfo info)
    {
        info = default;
        lock (_lock)
        {
            if (destination == 0 || _backend.DeviceGeneration != generation || !TryGetDirectLocked(sub, out var latest))
                return false;

            void* texture = null;
            void* device = null;
            try
            {
                if (Failed(QueryInterface((void*)destination, IID_ID3D11Texture2D, out texture)) || texture == null)
                    return false;
                DeviceChild_GetDevice(texture, out device);
                if (device != _backend.Device) return false;
                Texture2D_GetDesc(texture, out var desc);
                if (desc.Width != latest.Width || desc.Height != latest.Height ||
                    desc.Format != DXGI_FORMAT_B8G8R8A8_UNORM || desc.MipLevels != 1 || desc.ArraySize != 1 ||
                    desc.SampleDesc.Count != 1 || desc.SampleDesc.Quality != 0 ||
                    desc.Usage is not (D3D11_USAGE_DEFAULT or D3D11_USAGE_STAGING) ||
                    (desc.MiscFlags & D3D11_RESOURCE_MISC_SHARED_KEYEDMUTEX) != 0)
                    return false;

                // Pending mirror writes belong to the next sequence.
                if (!FrameOpen) _backend.FlushUploadsLocked();
                void* source = _store.GetMappedTextureLocked(_directSource!, latest.Width, latest.Height);
                if (source == null || source == texture) return false;
                Context_CopyResource(_backend.Context, texture, source);
                // Damage was retired at publication. Consume only this reader's notification.
                sub.Pending = null;
                info = latest;
                return true;
            }
            finally
            {
                SafeRelease(ref device);
                SafeRelease(ref texture);
            }
        }
    }

    private sealed class DirectSubscription(FramePublisher? publisher, Action callback) : IHvRdpDirectGpuFrameReader
    {
        private FramePublisher? _owner = publisher;
        internal bool Closed => Volatile.Read(ref _owner) == null;
        internal Action Callback { get; } = callback;
        internal HvRdpDirectGpuFrameInfo? Pending;

        public HvRdpDirectGpuDeviceLease? AcquireDevice()
        {
            if (Volatile.Read(ref _owner) is not { } owner) return null;
            lock (owner._lock)
            {
                var backend = owner._backend;
                if (Closed || owner._disposed || !backend.IsHardwareD3D11) return null;
                return new(backend.AdapterLuid, backend.DeviceGeneration, (nint)backend.Device, (nint)backend.Context);
            }
        }

        public bool TryPeekLatest(out HvRdpDirectGpuFrameInfo info)
        {
            info = default;
            if (Volatile.Read(ref _owner) is not { } owner) return false;
            lock (owner._lock) return owner.TryGetDirectLocked(this, out info);
        }

        public bool TryCopyLatestTo(nint destinationTexture, long expectedDeviceGeneration, out HvRdpDirectGpuFrameInfo info)
        {
            info = default;
            return Volatile.Read(ref _owner) is { } owner &&
                owner.CopyDirect(this, destinationTexture, expectedDeviceGeneration, out info);
        }

        public ulong RequestCpu() => Volatile.Read(ref _owner)?.RequestCpuFromSubscriber(this) ?? 0;

        public void Dispose() => Interlocked.Exchange(ref _owner, null)?.RemoveDirect(this);
    }
}

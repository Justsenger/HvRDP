using HvRDP.Codecs;
using HvRDP.Memory;
using static HvRDP.Graphics.D3D11ComInterop;

namespace HvRDP.Graphics;

internal sealed unsafe partial class GfxSurfacePipeline : IDisposable
{
    private const int FrameDirtyCap = 64;

    private readonly object _lock = new();
    private readonly FrameCompositor _compositor;
    private readonly Action _signalDispatcher;
    private readonly Action<uint> _recordCodecMask;
    private readonly Action<int, int>? _onGpuOutputDimensionsReady;
    private readonly IGfxSoftwareCodecProvider? _softwareCodecs;
    private readonly bool _forceDisableH264;
    private readonly bool _forceDisableHevc;

    private void* _dev;
    private void* _ctx;
    private void* _dxgiMgr;
    private uint _resetToken;
    private bool _mfStarted;
    private bool _canDxgiMft;
    private long _adapterLuid;
    private volatile bool _isHardwareD3D11;

    private void* _vsQuad;
    private void* _psSolidFill;
    private void* _psAvc420;
    private void* _psAvc444Luma;
    private void* _psAvc444ChromaV1;
    private void* _psAvc444ChromaV2;
    private void* _psAvc444ToBgra;
    private void* _rsNone;
    private void* _paramsCb;
    private void* _samplingCb;

    private void* _stagingTex;
    private int _stagingW;
    private int _stagingH;
    private void* _probeTex;

    private readonly SharedTexturePool _pool;
    private readonly List<GfxSurface> _surfaces = new(8);
    private CacheSlot[] _cache = [];
    private long _surfaceBytes;
    private long _cacheBytes;

    private readonly NsCodecDecoder _nsCodec = new();
    private volatile bool _activeHevc;
    public bool ActiveHevc => _activeHevc;

    private uint _confirmedCapsVersion;
    private uint _confirmedCapsFlags;

    private int _outputWidth;
    private int _outputHeight;
    private readonly List<GfxSurface> _mappings = [];
    private bool HasMappedSurface => _mappings.Count != 0;
    private bool _inFrame;
    private uint _activeFrameId;
    private uint _totalFramesDecoded;
    private long _syncedCpuSeq;

    private bool _awaitingFullResizeFrame;
    private bool _resizeDeferredPending;
    private ulong _resizeGateStartMs;
    private bool _disposed;

    public GfxSurfacePipeline(
        FrameCompositor compositor,
        Action signalDispatcher,
        Action<uint> recordCodecMask,
        Action<int, int>? onGpuOutputDimensionsReady = null,
        IGfxSoftwareCodecProvider? softwareCodecs = null,
        bool forceSoftwareRendering = false,
        bool forceDisableH264 = false,
        bool forceDisableHevc = false)
    {
        _compositor = compositor;
        _signalDispatcher = signalDispatcher;
        _recordCodecMask = recordCodecMask;
        _onGpuOutputDimensionsReady = onGpuOutputDimensionsReady;
        _softwareCodecs = softwareCodecs;
        _forceDisableH264 = forceDisableH264;
        _forceDisableHevc = forceDisableHevc;

        if (!forceSoftwareRendering && TryInitD3D11())
        {
            _isHardwareD3D11 = true;
        }
        else
        {
            ReleaseD3D11Objects();
            _isHardwareD3D11 = false;
        }

        _pool = new SharedTexturePool(_adapterLuid);
    }

    private int _deviceLosses;
    internal int PollDispatcher()
    {
        if (IsDeviceLoss(DeviceStatus))
            throw new HvRdpProtocolException(HvRdpErrorCode.CodecError, "D3D11 device lost.");
        int wait = GetResizeGateWaitTimeoutMs((ulong)Environment.TickCount64);
        return wait < 0 || wait > 1000 ? 1000 : wait;
    }

    internal int DeviceStatus
    {
        get { lock (_lock) return _disposed || _dev == null ? S_OK : Device_GetDeviceRemovedReason(_dev); }
    }

    internal static bool IsDeviceLoss(int hr) => (uint)hr is 0x887A0005u or 0x887A0006u or 0x887A0007u or 0x887A0020u;

    // Only the receive worker may replace the device, after all loops have stopped.
    internal bool RecoverDevice(int status)
    {
        lock (_lock)
        {
            if (_disposed || !_isHardwareD3D11 || !IsDeviceLoss(status)) return false;
            _isHardwareD3D11 = false;
            DropAllSurfacesAndCache();
            _pool.ResetDevice(0);
            ReleaseD3D11Objects();
            if (++_deviceLosses == 1 && TryInitD3D11())
            {
                _pool.ResetDevice(_adapterLuid);
                _isHardwareD3D11 = true;
            }
            else
            {
                ReleaseD3D11Objects();
                _pool.RequestCpuFallback();
            }
            return true;
        }
    }

    public bool IsHardwareD3D11 => _isHardwareD3D11;
    public long AdapterLuid => _adapterLuid;

    private int _videoDisabled;

    internal uint DeviceRefsAfterRelease { get; private set; }

    private void* _psScaleBgra;
    private GfxSurface? _mappedCanvas;

    internal bool DisableFailedVideoDecoders() => Interlocked.Exchange(ref _videoDisabled, 1) == 0;

    public bool CanDecodeH264 =>
        Volatile.Read(ref _videoDisabled) == 0 && _isHardwareD3D11 && !_forceDisableH264 && _canDxgiMft && DxgiVideoMftDecoder.IsH264MftAvailable();

    public bool CanDecodeHevc
    {
        get
        {
            if (Volatile.Read(ref _videoDisabled) != 0 || !_isHardwareD3D11 || _forceDisableHevc || !_canDxgiMft)
                return false;
            lock (_lock)
            {
                if (_disposed || _dev == null || !DeviceSupportsHevcVldMain(_dev))
                    return false;
            }
            return DxgiVideoMftDecoder.IsHevcMftAvailable();
        }
    }

    internal bool IsInFrame
    {
        get { lock (_lock) return _inFrame; }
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
        if (!_isHardwareD3D11)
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
            if (HasMappedSurface)
            {
                PublishOutputLocked((ulong)Environment.TickCount64, out pendingCallbacks, out wakeCpu, out gpuReadyDims);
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
            if (closedAll && HasMappedSurface)
            {
                GfxSurface? s = GetActiveMappingLocked();
                if (s is not null)
                {
                    s.FrameDirtyFull = true;
                    if (s.HasContent)
                        s.MarkGpuAhead(new HvRdpRect(0, 0, s.Width, s.Height));
                }
            }
        }
    }

    private ulong RequestCpuFromSubscriber()
    {
        ulong newEpoch;
        bool wakeCpu = false;

        lock (_lock)
        {
            (newEpoch, long seq) = _pool.RequestCpuFallback();
            if (!_disposed && HasMappedSurface && !_awaitingFullResizeFrame)
            {
                GfxSurface? s = GetActiveMappingLocked();
                if (s is { HasContent: true } && SubmitMappedFrameLocked(s))
                {
                    ClearMappedDirtyLocked(s);
                    _syncedCpuSeq = seq;
                    wakeCpu = true;
                }
            }
        }

        if (wakeCpu)
            _signalDispatcher();

        return newEpoch;
    }

    public void SetConfirmedCaps(uint version, uint flags)
    {
        lock (_lock)
        {
            _activeHevc = false;
            _confirmedCapsVersion = version;
            _confirmedCapsFlags = flags;
            _totalFramesDecoded = 0;
        }
    }

    public void DropAllSurfacesAndCache()
    {
        lock (_lock)
        {
            _pool.DiscardPendingFrame();
            FreeAllSurfacesLocked();
            EvictAllCacheLocked();
            _softwareCodecs?.ResetCodecs(resetClearCodec: true);
            _activeHevc = false;
            _confirmedCapsVersion = 0u;
            _confirmedCapsFlags = 0u;
            _inFrame = false;
            _awaitingFullResizeFrame = false;
            _resizeDeferredPending = false;
        }
    }

    internal void ResetConnection(bool keepLastFrame = false)
    {
        lock (_lock)
        {
            DropAllSurfacesAndCache();
            _activeFrameId = _totalFramesDecoded = 0;
            _outputWidth = _outputHeight = 0;
            _resizeGateStartMs = 0;
            if (!keepLastFrame) _pool.DiscardPendingFrame();
            _syncedCpuSeq = _pool.CurrentSequence;
        }
    }
}

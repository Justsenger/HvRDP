using HvRDP.Codecs;
using HvRDP.Memory;

namespace HvRDP.Graphics;

internal sealed partial class GfxSurfacePipeline : IDisposable
{
    private readonly object _lock = new();
    private readonly Action<uint> _recordCodecMask;
    private readonly IGfxSoftwareCodecProvider? _softwareCodecs;
    private readonly IHvRdpDiagnosticSink? _diagnostics;
    private readonly SurfaceStore _store;
    private readonly D3D11Backend _backend;
    private readonly FramePublisher _publisher;
    private bool _disposed;

    private readonly NsCodecDecoder _nsCodec = new();
    private volatile bool _activeHevc;
    public bool ActiveHevc => _activeHevc;

    private uint _confirmedCapsVersion;
    private uint _confirmedCapsFlags;
    private bool _inFrame;
    private uint _activeFrameId;
    private uint _totalFramesDecoded;

    public GfxSurfacePipeline(
        FrameCompositor compositor,
        Action signalDispatcher,
        Action<uint> recordCodecMask,
        Action<int, int>? onGpuOutputDimensionsReady = null,
        IGfxSoftwareCodecProvider? softwareCodecs = null,
        bool forceSoftwareRendering = false,
        bool forceDisableH264 = false,
        bool forceDisableHevc = false,
        IHvRdpDiagnosticSink? diagnostics = null)
    {
        _recordCodecMask = recordCodecMask;
        _softwareCodecs = softwareCodecs;
        _diagnostics = diagnostics;
        _backend = new(_lock, forceSoftwareRendering, forceDisableH264, forceDisableHevc, diagnostics);
        _store = new(_lock, _backend, softwareCodecs);
        _publisher = new(_lock, _store, _backend, compositor, signalDispatcher, onGpuOutputDimensionsReady);
    }

    internal int PollDispatcher()
    {
        if (IsDeviceLoss(DeviceStatus))
            throw new HvRdpProtocolException(HvRdpErrorCode.CodecError, "D3D11 device lost.");
        int wait = GetResizeGateWaitTimeoutMs((ulong)Environment.TickCount64);
        return wait < 0 || wait > 1000 ? 1000 : wait;
    }

    internal int DeviceStatus => _backend.DeviceStatus;
    internal static bool IsDeviceLoss(int hr) => D3D11Backend.IsDeviceLoss(hr);

    // Only the receive worker may replace the device, after all loops have stopped.
    internal bool RecoverDevice(int status)
    {
        bool recreated;
        int lossCount;
        lock (_lock)
        {
            if (_disposed || !IsHardwareD3D11 || !IsDeviceLoss(status)) return false;
            _backend.Suspend();
            DropAllSurfacesAndCache();
            _publisher.ResetDevice(0);
            recreated = _backend.Recreate();
            lossCount = _backend.DeviceLossCount;
            if (recreated)
            {
                _publisher.ResetDevice(_backend.AdapterLuid);
                _backend.Resume();
            }
            else _publisher.UseCpu();
        }
        IHvRdpDiagnosticSink.Report(
            _diagnostics,
            HvRdpDiagnosticKind.GraphicsDeviceLost,
            HvRdpDiagnosticSeverity.Warning,
            state: recreated ? 1L : 0L,
            value: lossCount,
            hresult: status);
        return true;
    }

    public bool IsHardwareD3D11 => _backend.IsHardwareD3D11;
    public long AdapterLuid => _backend.AdapterLuid;
    internal uint DeviceRefsAfterRelease => _backend.DeviceRefsAfterRelease;
    internal bool DisableFailedVideoDecoders() => _backend.DisableFailedVideoDecoders();
    public bool CanDecodeH264 => _backend.CanDecodeH264;
    public bool CanDecodeHevc => _backend.CanDecodeHevc;
    internal static bool SupportsVideo(bool isWarp, uint creationFlags, bool videoDevice) =>
        D3D11Backend.SupportsVideo(isWarp, creationFlags, videoDevice);

    internal bool IsInFrame
    {
        get { lock (_lock) return _inFrame; }
    }

    internal bool IsResizeGateActive => _publisher.IsResizeGateActive;
    internal bool IsResizeDeferredPending => _publisher.IsResizeDeferredPending;
    internal ulong ResizeGateStartMs => _publisher.ResizeGateStartMs;
    public int GetResizeGateWaitTimeoutMs(ulong nowMs) => _publisher.GetResizeGateWaitTimeoutMs(nowMs);
    public bool SyncGpuToCpuIfNeeded(ulong nowMs) => _publisher.SyncGpuToCpuIfNeeded(nowMs);
    public IDisposable SubscribeGpuFrames(Action onGpuFrameAvailable, out IHvRdpGpuFrameReader reader) =>
        _publisher.SubscribeGpuFrames(onGpuFrameAvailable, out reader);

    public void SetConfirmedCaps(uint version, uint flags)
    {
        lock (_lock)
        {
            _activeHevc = false;
            _confirmedCapsVersion = version;
            _confirmedCapsFlags = flags;
            _store.SmallCache = (flags & RdpgfxCapsFlags.SmallCache) != 0;
            _totalFramesDecoded = 0;
        }
    }

    public void DropAllSurfacesAndCache()
    {
        lock (_lock)
        {
            _publisher.DropPending();
            _store.FreeAllSurfacesLocked();
            _store.EvictAllCacheLocked();
            _softwareCodecs?.ResetCodecs(resetClearCodec: true);
            _activeHevc = false;
            _confirmedCapsVersion = 0;
            _confirmedCapsFlags = 0;
            _store.SmallCache = false;
            _inFrame = false;
        }
    }

    internal void ResetConnection(bool keepLastFrame = false)
    {
        lock (_lock)
        {
            DropAllSurfacesAndCache();
            _activeFrameId = _totalFramesDecoded = 0;
            _store.SetOutput(0, 0);
            _publisher.ResetConnection(keepLastFrame);
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            _publisher.Dispose();
            _store.Dispose();
            _softwareCodecs?.Dispose();
            _backend.ReleaseD3D11Objects();
        }
    }
}

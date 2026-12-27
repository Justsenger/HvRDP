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
    private readonly Func<long> _nowMs;
    private bool _disposed;
    private int _firstDeviceLoss;
    private TaskCompletionSource? _hardwareReady;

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
        IHvRdpDiagnosticSink? diagnostics = null, Func<long>? nowMs = null)
    {
        _recordCodecMask = recordCodecMask;
        _softwareCodecs = softwareCodecs;
        _diagnostics = diagnostics;
        _nowMs = nowMs ?? (static () => Environment.TickCount64);
        _backend = new(_lock, forceSoftwareRendering, forceDisableH264, forceDisableHevc, diagnostics, _nowMs);
        _store = new(_lock, _backend, softwareCodecs);
        _publisher = new(_lock, _store, _backend, compositor, signalDispatcher, onGpuOutputDimensionsReady);
    }

    internal Task? HardwareReady
    {
        get { lock (_lock) return _hardwareReady?.Task; }
    }

    internal int PollDispatcher()
    {
        ulong now = (ulong)_nowMs();
        int wait = 1000;
        lock (_lock)
        {
            if (_disposed) return Timeout.Infinite;
            if (IsHardwareD3D11)
            {
                int status = FirstDeviceLoss;
                if (status == 0) status = DeviceStatus;
                if (IsDeviceLoss(status))
                {
                    ObserveDeviceLoss(status);
                    throw new HvRdpProtocolException(HvRdpErrorCode.CodecError, $"D3D11 device lost (0x{status:X8}).");
                }
            }
            else if (_hardwareReady is { } ready)
            {
                if (_backend.TryStageDevice()) ready.TrySetResult();
                int delay = _backend.RetryDelayMs;
                if (delay >= 0) wait = Math.Min(wait, delay);
            }
        }
        int resize = GetResizeGateWaitTimeoutMs(now);
        if (resize >= 0) wait = Math.Min(wait, resize);
        Action[]? callbacks;
        (int W, int H)? dims;
        lock (_lock)
        {
            if (_inFrame) return wait;
            wait = _publisher.RetryGpuOutputLocked(now, wait, out callbacks, out dims);
        }
        _publisher.Notify(callbacks, false, dims);
        return wait;
    }

    internal int DeviceStatus => _backend.DeviceStatus;
    internal long DeviceGeneration => _backend.DeviceGeneration;
    internal int FirstDeviceLoss => Volatile.Read(ref _firstDeviceLoss);
    internal static bool IsDeviceLoss(int hr) => D3D11Backend.IsDeviceLoss(hr);

    internal void ObserveDeviceLoss(int status)
    {
        if (IsDeviceLoss(status)) Interlocked.CompareExchange(ref _firstDeviceLoss, status, 0);
    }

    internal bool RecoverDevice(int status) => RecoverDevice(status, DeviceGeneration);

    // Only the receive worker may replace the device, after all loops have stopped.
    internal bool RecoverDevice(int status, long generation)
    {
        bool recreated;
        int lossCount;
        lock (_lock)
        {
            if (_disposed || generation != DeviceGeneration || !IsHardwareD3D11 || !IsDeviceLoss(status))
                return false;

            ObserveDeviceLoss(status);
            status = Interlocked.Exchange(ref _firstDeviceLoss, 0);
            _backend.Suspend();
            DropAllSurfacesAndCache();
            _publisher.ResetDevice(0);
            recreated = _backend.Recreate();
            lossCount = _backend.DeviceLossCount;
            if (recreated)
                ActivateDevice();
            else
                _hardwareReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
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

    private void ActivateDevice()
    {
        _publisher.ResetDevice(_backend.CandidateLuid);
        _hardwareReady = null;
        _backend.Resume();
    }

    public bool IsHardwareD3D11 => _backend.IsHardwareD3D11;
    public long AdapterLuid => _backend.AdapterLuid;
    internal uint DeviceRefsAfterRelease => _backend.DeviceRefsAfterRelease;
    internal bool DisableFailedVideoDecoders() => DisableFailedVideoDecoders(VideoCodecMask.All);
    internal bool DisableFailedVideoDecoders(VideoCodecMask mask) => _backend.DisableFailedVideoDecoders(mask);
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
        _publisher.SubscribeAcrossRecovery(onGpuFrameAvailable, out reader);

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
            _publisher.CancelGpuRetry();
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
            if (!_disposed && _hardwareReady is { } ready && (ready.Task.IsCompletedSuccessfully || _backend.TryStageDevice()))
                ActivateDevice();
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            _hardwareReady = null;
            _publisher.Dispose();
            _store.Dispose();
            _softwareCodecs?.Dispose();
            _backend.ReleaseD3D11Objects();
        }
    }
}

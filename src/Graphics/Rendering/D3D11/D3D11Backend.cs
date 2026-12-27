using static HvRDP.Graphics.D3D11ComInterop;

namespace HvRDP.Graphics;

internal sealed unsafe partial class D3D11Backend
{
    private readonly bool _forceDisableH264;
    private readonly bool _forceDisableHevc;
    private readonly IHvRdpDiagnosticSink? _diagnostics;

    private void* _dev;
    private void* _ctx;
    private void* _dxgiMgr;
    private uint _resetToken;
    private bool _mfStarted;
    private bool _canDxgiMft;
    private uint _vendorId;
    private uint _deviceId;
    private int _lastInitHResult;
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
    private int _deviceLosses;
    private int _videoDisabled;
    private readonly RecoveryPolicy _recovery;
    private readonly Func<int>? _readDeviceStatus;
    private long _deviceGeneration;

    // All transitions run under the pipeline lock. Only the last two losses can
    // contribute to the next storm. A long sleep ages them out automatically.
    internal sealed class RecoveryPolicy(Func<long> nowMs)
    {
        private const int WindowMs = 60_000;
        private long? _older, _latest, _restoredAt;
        private long? _retryAt;
        private int _backoffMs;

        internal int RetryDelayMs => _retryAt is long deadline
            ? (int)Math.Clamp(deadline - nowMs(), 0, _backoffMs)
            : Timeout.Infinite;

        internal bool AllowRebuild()
        {
            if (_retryAt.HasValue) return false;
            long now = nowMs();
            if ((_latest ?? _restoredAt) is long last && now - last >= WindowMs)
                _backoffMs = 0;
            if (_older is long first && now - first < WindowMs)
            {
                BackOff();
                return false;
            }
            _older = _latest;
            _latest = now;
            return true;
        }

        internal void BackOff()
        {
            _backoffMs = _backoffMs == 0 ? 120_000 : Math.Min(900_000, _backoffMs * 2);
            _retryAt = nowMs() + _backoffMs;
            _older = _latest = null;
        }

        internal void Restored()
        {
            _retryAt = null;
            _older = _latest = null;
            _restoredAt = nowMs();
        }
    }

    internal uint DeviceRefsAfterRelease { get; private set; }

    private void* _psScaleBgra;

    private readonly object _lock;
    internal void* Device => _dev;
    internal void* Context => _ctx;
    internal bool IsHardwareD3D11 => _isHardwareD3D11;
    internal long CandidateLuid => _adapterLuid;
    internal long AdapterLuid => _isHardwareD3D11 ? _adapterLuid : 0;
    internal int RetryDelayMs => _recovery.RetryDelayMs;
    internal long DeviceGeneration => Volatile.Read(ref _deviceGeneration);
    internal int DeviceLossCount => _deviceLosses;

    internal D3D11Backend(object gate, bool forceSoftwareRendering, bool forceDisableH264, bool forceDisableHevc,
        IHvRdpDiagnosticSink? diagnostics = null, Func<long>? nowMs = null, Func<int>? readDeviceStatus = null)
    {
        _lock = gate;
        _forceDisableH264 = forceDisableH264;
        _forceDisableHevc = forceDisableHevc;
        _diagnostics = diagnostics;
        _readDeviceStatus = readDeviceStatus;

        _recovery = new(nowMs ?? (static () => Environment.TickCount64));
        if (forceSoftwareRendering)
            ReportDeviceInitialized();
        else if (TryInitD3D11())
            Resume();
    }

    private void ReportDeviceInitialized()
    {
        if (_diagnostics is null)
            return;

        long caps = (_isHardwareD3D11 ? 1L : 0L) |
                    (_canDxgiMft ? 2L : 0L) |
                    (VideoEnabled(VideoCodecMask.H264) ? 4L : 0L) |
                    (VideoEnabled(VideoCodecMask.Hevc) ? 8L : 0L);
        IHvRdpDiagnosticSink.Report(
            _diagnostics,
            HvRdpDiagnosticKind.GraphicsDeviceInitialized,
            _isHardwareD3D11 && _lastInitHResult == S_OK ? HvRdpDiagnosticSeverity.Information : HvRdpDiagnosticSeverity.Warning,
            state: caps,
            value: ((long)_vendorId << 32) | _deviceId,
            hresult: _lastInitHResult);
    }

    internal void Suspend() => _isHardwareD3D11 = false;

    internal bool Recreate()
    {
        ReleaseD3D11Objects();
        _deviceLosses++;
        if (!_recovery.AllowRebuild()) return false;
        if (TryInitD3D11()) return true;
        _recovery.BackOff();
        return false;
    }

    // A successful probe remains invisible to the active CPU connection.
    internal bool TryStageDevice()
    {
        if (RetryDelayMs != 0 || _dev != null) return false;
        if (TryInitD3D11())
        {
            _recovery.Restored();
            return true;
        }
        _recovery.BackOff();
        return false;
    }

    internal void Resume()
    {
        Interlocked.Increment(ref _deviceGeneration);
        _isHardwareD3D11 = true;
        ReportDeviceInitialized();
    }

    internal int DeviceStatus
    {
        get { lock (_lock) return _dev == null ? S_OK : _readDeviceStatus?.Invoke() ?? Device_GetDeviceRemovedReason(_dev); }
    }

    internal static bool IsDeviceLoss(int hr) =>
        hr is MF_E_DXGI_DEVICE_NOT_INITIALIZED or MF_E_DXGI_NEW_VIDEO_DEVICE ||
        (uint)hr is 0x887A0005u or 0x887A0006u or 0x887A0007u or 0x887A0020u;

    internal bool DisableFailedVideoDecoders() => DisableFailedVideoDecoders(VideoCodecMask.All);

    internal bool DisableFailedVideoDecoders(VideoCodecMask mask)
    {
        int bits = (int)(mask & VideoCodecMask.All);
        return (Interlocked.Or(ref _videoDisabled, bits) & bits) != bits;
    }

    internal bool VideoEnabled(VideoCodecMask codec) =>
        _isHardwareD3D11 && _canDxgiMft && (Volatile.Read(ref _videoDisabled) & (int)codec) == 0 &&
        (codec == VideoCodecMask.H264 ? !_forceDisableH264 : !_forceDisableHevc);

    public bool CanDecodeH264 => VideoEnabled(VideoCodecMask.H264) && DxgiVideoMftDecoder.IsH264MftAvailable();

    public bool CanDecodeHevc
    {
        get
        {
            if (!VideoEnabled(VideoCodecMask.Hevc))
                return false;
            lock (_lock)
            {
                if (!VideoEnabled(VideoCodecMask.Hevc) || _dev == null || !DeviceSupportsHevcVldMain(_dev))
                    return false;
            }
            return DxgiVideoMftDecoder.IsHevcMftAvailable();
        }
    }

    internal static bool SupportsVideo(bool isWarp, uint creationFlags, bool videoDevice) =>
        !isWarp && videoDevice && (creationFlags & D3D11_CREATE_DEVICE_VIDEO_SUPPORT) != 0;

    private bool TryInitD3D11()
    {
        _lastInitHResult = E_FAIL;
        bool initialized = false;
        nint[] candidates = [];
        try
        {
            if (!EnsureLoaded()) return false;

            // Share one filtered physical-adapter snapshot across both passes:
            // try VIDEO_SUPPORT on every physical card before falling back to render-only.
            candidates = EnumerateHardwareAdapterCandidates();
            for (int pass = 0; pass < 2; pass++)
            {
                bool video = pass == 0;
                for (int i = 0; i < candidates.Length; i++)
                {
                    void* candidate = (void*)candidates[i];
                    if (candidate != null && TryCandidate(candidate, video))
                    {
                        initialized = true;
                        return true;
                    }
                }
            }
            return false;
        }
        catch (Exception ex) when (ex is OutOfMemoryException or System.Runtime.InteropServices.COMException)
        {
            _lastInitHResult = ex.HResult;
            return false;
        }
        finally
        {
            for (int i = 0; i < candidates.Length; i++)
                ReleaseRaw((void*)candidates[i]);
            if (!initialized) ReportDeviceInitialized();
        }
    }

    private bool TryCandidate(void* adapter, bool video)
    {
        bool ready = false;
        try
        {
            uint flags = D3D11_CREATE_DEVICE_BGRA_SUPPORT | (video ? D3D11_CREATE_DEVICE_VIDEO_SUPPORT : 0u);
            int hr = D3D11CreateDevice(adapter, adapter == null ? D3D_DRIVER_TYPE_HARDWARE : D3D_DRIVER_TYPE_UNKNOWN,
                flags, [D3D_FEATURE_LEVEL_11_1, D3D_FEATURE_LEVEL_11_0], out _dev, out _, out _ctx);
            if (Succeeded(hr) && _dev != null && _ctx != null)
            {
                ReadDeviceIdentity();
                if (adapter != null && Succeeded(Adapter1_GetDesc1(adapter, out DXGI_ADAPTER_DESC1 expected)) &&
                    _adapterLuid != expected.AdapterLuid.ToInt64())
                {
                    hr = E_FAIL;
                }
                else
                {
                    hr = CreateRenderResources();
                    if (Succeeded(hr) && video)
                    {
                        bool anyProfile = (_forceDisableH264 && _forceDisableHevc) ||
                            (!_forceDisableH264 && CheckDecoderSupport(_dev, D3D11_DECODER_PROFILE_H264_VLD_NOFGT, 1920, 1080, out _, out _)) ||
                            (!_forceDisableHevc && CheckDecoderSupport(_dev, D3D11_DECODER_PROFILE_HEVC_VLD_MAIN, 1920, 1080, out _, out _));
                        hr = anyProfile ? StartVideo() : E_FAIL;
                    }
                    // A driver reset during shader or MF setup invalidates this candidate too.
                    if (Succeeded(hr)) hr = DeviceStatus;
                }
                ready = Succeeded(hr);
            }
            if (!ready) _lastInitHResult = Failed(hr) ? hr : E_FAIL;
            else if (video) _lastInitHResult = S_OK;
            return ready;
        }
        finally
        {
            if (!ready) ReleaseD3D11Objects();
        }
    }

    private void ReadDeviceIdentity()
    {
        void* mt = null;
        void* dxgiDev = null;
        void* adapter = null;
        try
        {
            if (Succeeded(QueryInterface(_dev, IID_ID3D10Multithread, out mt)) && mt != null)
                Multithread_SetProtected(mt, true);

            if (Succeeded(QueryInterface(_dev, IID_IDXGIDevice, out dxgiDev)) && dxgiDev != null &&
                Succeeded(DxgiDevice_GetAdapter(dxgiDev, out adapter)) && adapter != null &&
                Succeeded(Adapter_GetDesc(adapter, out DXGI_ADAPTER_DESC desc)))
            {
                _adapterLuid = desc.AdapterLuid.ToInt64();
                _vendorId = desc.VendorId;
                _deviceId = desc.DeviceId;
            }
        }
        finally
        {
            SafeRelease(ref adapter);
            SafeRelease(ref dxgiDev);
            SafeRelease(ref mt);
        }
    }

    private int CreateRenderResources()
    {
        int hr;
        if (Failed(hr = Device_CreateVertexShader(_dev, HlslShaders.VsQuad, out _vsQuad)) ||
            Failed(hr = Device_CreatePixelShader(_dev, HlslShaders.PsScaleBgra, out _psScaleBgra)) ||
            Failed(hr = Device_CreatePixelShader(_dev, HlslShaders.PsSolidFill, out _psSolidFill)) ||
            Failed(hr = Device_CreatePixelShader(_dev, HlslShaders.PsAvc420, out _psAvc420)) ||
            Failed(hr = Device_CreatePixelShader(_dev, HlslShaders.PsAvc444Luma, out _psAvc444Luma)) ||
            Failed(hr = Device_CreatePixelShader(_dev, HlslShaders.PsAvc444ChromaV1, out _psAvc444ChromaV1)) ||
            Failed(hr = Device_CreatePixelShader(_dev, HlslShaders.PsAvc444ChromaV2, out _psAvc444ChromaV2)) ||
            Failed(hr = Device_CreatePixelShader(_dev, HlslShaders.PsAvc444ToBgra, out _psAvc444ToBgra)))
            return hr;

        D3D11_RASTERIZER_DESC rd = new()
        {
            FillMode = D3D11_FILL_SOLID,
            CullMode = D3D11_CULL_NONE,
            DepthClipEnable = 1,
        };
        if (Failed(hr = Device_CreateRasterizerState(_dev, in rd, out _rsNone))) return hr;

        D3D11_BUFFER_DESC cbd = new()
        {
            ByteWidth = (uint)sizeof(GfxParamsCB),
            Usage = D3D11_USAGE_DEFAULT,
            BindFlags = D3D11_BIND_CONSTANT_BUFFER,
        };
        if (Failed(hr = Device_CreateBuffer(_dev, in cbd, out _paramsCb))) return hr;
        return Device_CreateBuffer(_dev, in cbd, out _samplingCb);
    }

    private int StartVideo()
    {
        int hr = QueryInterface(_dev, IID_ID3D11VideoDevice, out void* video);
        bool available = Succeeded(hr) && video != null;
        SafeRelease(ref video);
        if (Failed(hr)) return hr;
        if (!SupportsVideo(false, Device_GetCreationFlags(_dev), available) || !IsMediaFoundationLoaded)
            return E_FAIL;

        if (Failed(hr = MFStartup())) return hr;
        _mfStarted = true;
        if (Failed(hr = MFCreateDXGIDeviceManager(out _resetToken, out _dxgiMgr))) return hr;
        if (_dxgiMgr == null) return E_FAIL;
        if (Failed(hr = DxgiManager_ResetDevice(_dxgiMgr, _dev, _resetToken))) return hr;
        _canDxgiMft = true;
        return S_OK;
    }

    internal void ReleaseD3D11Objects()
    {
        _isHardwareD3D11 = false;
        _canDxgiMft = false;
        _resetToken = 0;
        _vendorId = 0;
        _deviceId = 0;
        _adapterLuid = 0;
        _stagingW = _stagingH = 0;
        SafeRelease(ref _stagingTex);
        SafeRelease(ref _probeTex);
        SafeRelease(ref _paramsCb);
        SafeRelease(ref _samplingCb);
        SafeRelease(ref _rsNone);
        SafeRelease(ref _psAvc444ToBgra);
        SafeRelease(ref _psAvc444ChromaV2);
        SafeRelease(ref _psAvc444ChromaV1);
        SafeRelease(ref _psAvc444Luma);
        SafeRelease(ref _psAvc420);
        SafeRelease(ref _psScaleBgra);
        SafeRelease(ref _psSolidFill);
        SafeRelease(ref _vsQuad);
        SafeRelease(ref _dxgiMgr);

        if (_mfStarted)
        {
            _ = MFShutdown();
            _mfStarted = false;
        }

        if (_ctx != null)
        {
            Context_ClearState(_ctx);
            Context_Flush(_ctx);
        }

        SafeRelease(ref _ctx);
        if (_dev != null) DeviceRefsAfterRelease = SafeRelease(ref _dev);
    }
}

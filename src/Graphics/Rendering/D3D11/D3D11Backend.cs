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

    internal uint DeviceRefsAfterRelease { get; private set; }

    private void* _psScaleBgra;

    private readonly object _lock;
    internal void* Device => _dev;
    internal void* Context => _ctx;
    internal bool IsHardwareD3D11 => _isHardwareD3D11;
    internal long AdapterLuid => _adapterLuid;
    internal int DeviceLossCount => _deviceLosses;

    internal D3D11Backend(object gate, bool forceSoftwareRendering, bool forceDisableH264, bool forceDisableHevc,
        IHvRdpDiagnosticSink? diagnostics = null)
    {
        _lock = gate;
        _forceDisableH264 = forceDisableH264;
        _forceDisableHevc = forceDisableHevc;
        _diagnostics = diagnostics;

        if (!forceSoftwareRendering && TryInitD3D11())
        {
            _isHardwareD3D11 = true;
        }
        else
        {
            ReleaseD3D11Objects();
            _isHardwareD3D11 = false;
        }

        ReportDeviceInitialized();
    }

    private void ReportDeviceInitialized()
    {
        if (_diagnostics is null)
            return;

        long caps = (_isHardwareD3D11 ? 1L : 0L) |
                    (_canDxgiMft ? 2L : 0L) |
                    (_isHardwareD3D11 && !_forceDisableH264 && _canDxgiMft ? 4L : 0L) |
                    (_isHardwareD3D11 && !_forceDisableHevc && _canDxgiMft ? 8L : 0L);
        IHvRdpDiagnosticSink.Report(
            _diagnostics,
            HvRdpDiagnosticKind.GraphicsDeviceInitialized,
            _isHardwareD3D11 ? HvRdpDiagnosticSeverity.Information : HvRdpDiagnosticSeverity.Warning,
            state: caps,
            value: ((long)_vendorId << 32) | _deviceId,
            hresult: _isHardwareD3D11 ? 0 : _lastInitHResult);
    }

    internal void Suspend() => _isHardwareD3D11 = false;

    internal bool Recreate()
    {
        ReleaseD3D11Objects();
        if (++_deviceLosses == 1 && TryInitD3D11())
        {
            _isHardwareD3D11 = true;
            ReportDeviceInitialized();
            return true;
        }
        ReleaseD3D11Objects();
        _isHardwareD3D11 = false;
        ReportDeviceInitialized();
        return false;
    }

    internal void Resume() => _isHardwareD3D11 = true;

    internal int DeviceStatus
    {
        get { lock (_lock) return _dev == null ? S_OK : Device_GetDeviceRemovedReason(_dev); }
    }

    internal static bool IsDeviceLoss(int hr) => (uint)hr is 0x887A0005u or 0x887A0006u or 0x887A0007u or 0x887A0020u;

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
                if (_dev == null || !DeviceSupportsHevcVldMain(_dev))
                    return false;
            }
            return DxgiVideoMftDecoder.IsHevcMftAvailable();
        }
    }

    internal static bool SupportsVideo(bool isWarp, uint creationFlags, bool videoDevice) =>
        !isWarp && videoDevice && (creationFlags & D3D11_CREATE_DEVICE_VIDEO_SUPPORT) != 0;

    private bool TryInitD3D11()
    {
        if (!EnsureLoaded())
            return false;

        Span<uint> levels = [D3D_FEATURE_LEVEL_11_1, D3D_FEATURE_LEVEL_11_0];
        int hr = E_FAIL;

        void* preferred = PickDisplayHardwareAdapter();
        if (preferred != null)
        {
            hr = D3D11CreateDevice(preferred, D3D_DRIVER_TYPE_UNKNOWN, D3D11_CREATE_DEVICE_BGRA_SUPPORT | D3D11_CREATE_DEVICE_VIDEO_SUPPORT, levels, out _dev, out _, out _ctx);
            if (Failed(hr))
                hr = D3D11CreateDevice(preferred, D3D_DRIVER_TYPE_UNKNOWN, D3D11_CREATE_DEVICE_BGRA_SUPPORT, levels, out _dev, out _, out _ctx);
            SafeRelease(ref preferred);
        }

        if (Failed(hr))
            hr = D3D11CreateDevice(null, D3D_DRIVER_TYPE_HARDWARE, D3D11_CREATE_DEVICE_BGRA_SUPPORT | D3D11_CREATE_DEVICE_VIDEO_SUPPORT, levels, out _dev, out _, out _ctx);
        if (Failed(hr))
            hr = D3D11CreateDevice(null, D3D_DRIVER_TYPE_HARDWARE, D3D11_CREATE_DEVICE_BGRA_SUPPORT, levels, out _dev, out _, out _ctx);

        if (Failed(hr) || _dev == null || _ctx == null)
        {
            _lastInitHResult = hr;
            return false;
        }

        if (Succeeded(QueryInterface(_dev, IID_ID3D10Multithread, out void* mt)) && mt != null)
        {
            Multithread_SetProtected(mt, true);
            SafeRelease(ref mt);
        }

        if (Succeeded(QueryInterface(_dev, IID_IDXGIDevice, out void* dxgiDev)) && dxgiDev != null)
        {
            if (Succeeded(DxgiDevice_GetAdapter(dxgiDev, out void* adapter)) && adapter != null)
            {
                if (Succeeded(Adapter_GetDesc(adapter, out DXGI_ADAPTER_DESC desc)))
                {
                    _adapterLuid = desc.AdapterLuid.ToInt64();
                    _vendorId = desc.VendorId;
                    _deviceId = desc.DeviceId;
                }
                SafeRelease(ref adapter);
            }
            SafeRelease(ref dxgiDev);
        }

        hr = Device_CreateVertexShader(_dev, HlslShaders.VsQuad, out _vsQuad);
        hr |= Device_CreatePixelShader(_dev, HlslShaders.PsScaleBgra, out _psScaleBgra);
        hr |= Device_CreatePixelShader(_dev, HlslShaders.PsSolidFill, out _psSolidFill);
        hr |= Device_CreatePixelShader(_dev, HlslShaders.PsAvc420, out _psAvc420);
        hr |= Device_CreatePixelShader(_dev, HlslShaders.PsAvc444Luma, out _psAvc444Luma);
        hr |= Device_CreatePixelShader(_dev, HlslShaders.PsAvc444ChromaV1, out _psAvc444ChromaV1);
        hr |= Device_CreatePixelShader(_dev, HlslShaders.PsAvc444ChromaV2, out _psAvc444ChromaV2);
        hr |= Device_CreatePixelShader(_dev, HlslShaders.PsAvc444ToBgra, out _psAvc444ToBgra);

        D3D11_RASTERIZER_DESC rd = new()
        {
            FillMode = D3D11_FILL_SOLID,
            CullMode = D3D11_CULL_NONE,
            DepthClipEnable = 1,
        };
        hr |= Device_CreateRasterizerState(_dev, in rd, out _rsNone);

        D3D11_BUFFER_DESC cbd = new()
        {
            ByteWidth = (uint)sizeof(GfxParamsCB),
            Usage = D3D11_USAGE_DEFAULT,
            BindFlags = D3D11_BIND_CONSTANT_BUFFER,
        };
        hr |= Device_CreateBuffer(_dev, in cbd, out _paramsCb);
        hr |= Device_CreateBuffer(_dev, in cbd, out _samplingCb);

        if (Failed(hr))
        {
            _lastInitHResult = hr;
            return false;
        }

        bool videoDevice = Succeeded(QueryInterface(_dev, IID_ID3D11VideoDevice, out void* video)) && video != null;
        SafeRelease(ref video);
        if (SupportsVideo(isWarp: false, Device_GetCreationFlags(_dev), videoDevice) &&
            IsMediaFoundationLoaded && Succeeded(MFStartup()))
        {
            _mfStarted = true;
            if (Succeeded(MFCreateDXGIDeviceManager(out _resetToken, out _dxgiMgr)) && _dxgiMgr != null &&
                Succeeded(DxgiManager_ResetDevice(_dxgiMgr, _dev, _resetToken)))
            {
                _canDxgiMft = true;
            }
        }

        return true;
    }

    internal void ReleaseD3D11Objects()
    {
        _canDxgiMft = false;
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
        DeviceRefsAfterRelease = SafeRelease(ref _dev);
    }
}

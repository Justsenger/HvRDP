using static HvRDP.Graphics.D3D11ComInterop;

namespace HvRDP.Graphics;

internal sealed unsafe partial class GfxSurfacePipeline
{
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

        if (gpuDims.HasValue)
            _onGpuOutputDimensionsReady?.Invoke(gpuDims.Value.W, gpuDims.Value.H);
        if (wakeCpu)
            _signalDispatcher();
        if (gpuCallbacks is not null)
            InvokeCallbacksSafely(gpuCallbacks);

        return waitMs;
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
            return false;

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
                    _adapterLuid = desc.AdapterLuid.ToInt64();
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
            return false;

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

    private GfxSurface? FindSurfaceLocked(ushort surfaceId)
    {
        for (int i = 0; i < _surfaces.Count; i++)
        {
            if (_surfaces[i].SurfaceId == surfaceId)
                return _surfaces[i];
        }
        return null;
    }

    private void EnsureCacheSlotCapacityLocked(ushort slot)
    {
        if (slot < _cache.Length)
            return;
        int nextCap = Math.Max(64, _cache.Length);
        while (nextCap <= slot)
            nextCap *= 2;
        if (nextCap > HvRdpLimits.MaxBitmapCacheSlots)
            nextCap = HvRdpLimits.MaxBitmapCacheSlots;
        Array.Resize(ref _cache, nextCap);
    }

    private void FreeAllSurfacesLocked()
    {
        for (int i = 0; i < _surfaces.Count; i++)
        {
            _softwareCodecs?.DeleteSurfaceContext(_surfaces[i].SurfaceId);
            _surfaces[i].Dispose();
        }
        _mappings.Clear();
        _mappedCanvas?.Dispose();
        _mappedCanvas = null;
        _surfaces.Clear();
        _surfaceBytes = 0;
    }

    private void EvictAllCacheLocked()
    {
        for (int i = 0; i < _cache.Length; i++)
            _cache[i].Release();
        _cacheBytes = 0;
    }

    private static bool IsValidSurfaceSize(int width, int height) =>
        width > 0 && height > 0 &&
        width <= HvRdpLimits.MaxSurfaceDimension &&
        height <= HvRdpLimits.MaxSurfaceDimension &&
        BgraBytes(width, height) <= HvRdpLimits.MaxFrameBufferBytes;

    private static long BgraBytes(int width, int height) => (long)width * height * 4L;

    private static void ForceOpaqueAlpha(byte[] buffer, int stride, HvRdpRect rect)
    {
        if (rect.IsEmpty)
            return;

        fixed (byte* basePtr = buffer)
        {
            int count = rect.Width;
            for (int y = rect.Top; y < rect.Bottom; y++)
            {
                uint* p32 = (uint*)(basePtr + (long)y * stride + (long)rect.Left * 4);
                int x = 0;
                if (((nuint)p32 & 7u) != 0 && x < count)
                    p32[x++] |= 0xFF000000u;

                ulong* p64 = (ulong*)(p32 + x);
                int pairs = (count - x) >> 1;
                for (int i = 0; i < pairs; i++)
                    p64[i] |= 0xFF000000FF000000UL;

                x += pairs << 1;
                if (x < count)
                    p32[x] |= 0xFF000000u;
            }
        }
    }

    private static void InvokeCallbacksSafely(Action[] callbacks)
    {
        for (int i = 0; i < callbacks.Length; i++)
        {
            try { callbacks[i](); } catch { }
        }
    }

    private void ReleaseD3D11Objects()
    {
        _canDxgiMft = false;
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

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed)
                return;
            _disposed = true;

            _pool.Dispose();
            FreeAllSurfacesLocked();
            EvictAllCacheLocked();
            _softwareCodecs?.Dispose();
            ReleaseD3D11Objects();
        }
    }

    private sealed class UnsupportedGpuSubscription : IDisposable, IHvRdpGpuFrameReader
    {
        public HvRdpGpuFrame? TakeLatest() => null;
        public ulong RequestCpu() => 0;
        public void Dispose() { }
    }

    private sealed class GpuFrameSubscription(GfxSurfacePipeline owner, Action callback) : IDisposable, IHvRdpGpuFrameReader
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

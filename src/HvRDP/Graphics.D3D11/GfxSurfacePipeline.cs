using HvRDP.Codecs;
using HvRDP.Memory;
using static HvRDP.Graphics.D3D11.D3D11ComInterop;

namespace HvRDP.Graphics.D3D11;

internal static class RdpgfxCapsFlags
{
    public const uint ThinClient = 0x00000001u;
    public const uint SmallCache = 0x00000002u;
    public const uint Avc420Enabled = 0x00000010u;
    public const uint AvcDisabled = 0x00000020u;
    public const uint AvcThinClient = 0x00000040u;
    public const uint ScaledMapDisable = 0x00000080u;
    public const uint ScpDisable = 0x00000100u;
    public const uint HevcEnable = 0x00000400u;
    public const uint AvcMmEnable = 0x00000800u;
    public const uint HevcI444 = 0x00002000u;
}

internal static class RdpgfxCapVersions
{
    public const uint V80 = 0x00080004u;
    public const uint V81 = 0x00080105u;
    public const uint V100 = 0x000A0002u;
    public const uint V101 = 0x000A0100u;
    public const uint V102 = 0x000A0200u;
    public const uint V103 = 0x000A0301u;
    public const uint V104 = 0x000A0400u;
    public const uint V105 = 0x000A0502u;
    public const uint V106 = 0x000A0600u;
    public const uint V106Compat = 0x000A0601u;
    public const uint V107 = 0x000A0701u;
    public const uint V111 = 0x000B0101u;
    public const uint V112 = 0x000B0200u;
    public const uint V113 = 0x000B0300u;
    public const uint V115 = 0x000B0500u;
}

internal static class RdpgfxCodecIds
{
    public const ushort Uncompressed = 0x0000;
    public const ushort NsCodec = 0x0001;
    public const ushort CaVideo = 0x0003;
    public const ushort ClearCodec = 0x0008;
    public const ushort CaProgressive = 0x0009;
    public const ushort Planar = 0x000A;
    public const ushort Avc420 = 0x000B;
    public const ushort Alpha = 0x000C;
    public const ushort CaProgressiveV2 = 0x000D;
    public const ushort Avc444 = 0x000E;
    public const ushort Avc444V2 = 0x000F;
    public const ushort Hevc420 = 0x0010;
}

internal static class RdpgfxObservedCodecBits
{
    public const uint Uncompressed = 0x01u;
    public const uint ClearCodec = 0x02u;
    public const uint Progressive = 0x04u;
    public const uint Planar = 0x08u;
    public const uint CaVideo = 0x10u;
    public const uint Avc420 = 0x20u;
    public const uint Avc444 = 0x40u;
    public const uint Hevc420 = 0x80u;
    public const uint NsCodec = 0x100u;
}

internal enum GfxSurfacePixelFormat : byte
{
    Xrgb8888 = 0x20,
    Argb8888 = 0x21,
}

/// <summary>
/// Pluggable software codec provider for <c>rdpgfx</c> CPU-decoded codecs (wired in M3 for ClearCodec, Planar, RFX Progressive, and CAVIDEO).
/// </summary>
internal interface IGfxSoftwareCodecProvider : IDisposable
{
    void ResetCodecs(bool resetClearCodec);
    void OnQualityConfirmed();
    void CreateSurfaceContext(ushort surfaceId, int width, int height);
    void DeleteSurfaceContext(ushort surfaceId);
    void DeleteEncodingContext(ushort surfaceId, uint contextId);
    bool ClearCodecNeedsExistingPixels(ReadOnlySpan<byte> data, int cmdWidth, int cmdHeight, HvRdpRect clampedDest);

    bool TryDecodeClearCodec(
        ReadOnlySpan<byte> data,
        int cmdWidth,
        int cmdHeight,
        Span<byte> surfaceMirror,
        int surfaceStride,
        GfxSurfacePixelFormat surfaceFormat,
        int destX,
        int destY,
        int surfaceWidth,
        int surfaceHeight);

    bool TryDecodePlanar(
        ReadOnlySpan<byte> data,
        int cmdWidth,
        int cmdHeight,
        Span<byte> surfaceMirror,
        int surfaceStride,
        GfxSurfacePixelFormat surfaceFormat,
        HvRdpRect clampedDest);

    bool TryDecodeProgressive(
        ushort surfaceId,
        uint frameId,
        bool isV2,
        ReadOnlySpan<byte> data,
        Span<byte> surfaceMirror,
        int surfaceStride,
        GfxSurfacePixelFormat surfaceFormat,
        int surfaceWidth,
        int surfaceHeight,
        int destX,
        int destY,
        Region16 invalidRegion, uint contextId = 0);

    bool TryDecodeRemoteFx(
        ReadOnlySpan<byte> data,
        Span<byte> surfaceMirror,
        int surfaceStride,
        GfxSurfacePixelFormat surfaceFormat,
        int surfaceWidth,
        int surfaceHeight,
        int destX,
        int destY,
        Region16 invalidRegion);
}

/// <summary>
/// Pure C# Direct3D 11 surface compositor, DXGI MFT H.264/AVC444/HEVC pipeline, 800ms post-resize transitional-black gate,
/// and 4-slot zero-copy shared NT handle texture publisher (with automatic software surface fallback if D3D11 is disabled/unavailable).
/// </summary>
internal sealed unsafe partial class GfxSurfacePipeline : IDisposable
{
    private const int FrameDirtyCap = 64;

    private sealed class GfxSurface : IDisposable
    {
        public ushort SurfaceId;
        public int Width;
        public int Height;
        public GfxSurfacePixelFormat PixelFormat;

        public void* TexBgra;
        public void* RtvBgra;
        public void* TexMoveScratch;

        public void* TexY444;
        public void* TexU444;
        public void* TexV444;
        public void* RtvY444;
        public void* RtvU444;
        public void* RtvV444;
        public void* SrvY444;
        public void* SrvU444;
        public void* SrvV444;

        public DxgiVideoMftDecoder? MainDecoder;
        public DxgiVideoMftDecoder? AuxDecoder;
        public bool? SharedV1Stream;
        public DxgiVideoMftDecoder? HevcDecoder;

        public Nv12GpuTexture MainNv12;
        public Nv12GpuTexture AuxNv12;
        public Nv12GpuTexture HevcNv12;

        public byte[]? CpuMirror;
        public int CpuStride;
        public bool GpuAheadValid;
        public HvRdpRect GpuAheadBox;

        public readonly HvRdpRect[] FrameDirty = new HvRdpRect[FrameDirtyCap];
        public int FrameDirtyCount;
        public bool FrameDirtyFull;
        public void* SrvBgra;
        public ulong? WindowId;
        public int SourceWidth;
        public int SourceHeight;
        public int TargetWidth;
        public int TargetHeight;
        public int OriginX;
        public int OriginY;
        public bool HasContent;
        public int PaintMinX = int.MaxValue;
        public int PaintMinY = int.MaxValue;
        public int PaintMaxX;
        public int PaintMaxY;

        public void MarkGpuAhead(HvRdpRect rect)
        {
            if (rect.IsEmpty)
                return;
            if (!GpuAheadValid)
            {
                GpuAheadBox = rect;
                GpuAheadValid = true;
            }
            else
            {
                GpuAheadBox = GpuAheadBox.UnionBounds(rect);
            }
        }

        public void RecordDirty(HvRdpRect rect)
        {
            if (!CheckedRect.TryClamp(rect.Left, rect.Top, rect.Right, rect.Bottom, Width, Height, out HvRdpRect r))
                return;

            HasContent = true;
            if (r.Left < PaintMinX) PaintMinX = r.Left;
            if (r.Top < PaintMinY) PaintMinY = r.Top;
            if (r.Right > PaintMaxX) PaintMaxX = r.Right;
            if (r.Bottom > PaintMaxY) PaintMaxY = r.Bottom;

            if (FrameDirtyFull)
                return;

            for (int i = 0; i < FrameDirtyCount; i++)
            {
                HvRdpRect existing = FrameDirty[i];
                if (existing.Contains(r))
                    return;
                if (r.Contains(existing))
                {
                    FrameDirty[i] = r;
                    return;
                }
            }

            if (FrameDirtyCount < FrameDirtyCap)
                FrameDirty[FrameDirtyCount++] = r;
            else
                FrameDirtyFull = true;
        }

        public void FreeYuv444()
        {
            SafeRelease(ref SrvV444);
            SafeRelease(ref SrvU444);
            SafeRelease(ref SrvY444);
            SafeRelease(ref RtvV444);
            SafeRelease(ref RtvU444);
            SafeRelease(ref RtvY444);
            SafeRelease(ref TexV444);
            SafeRelease(ref TexU444);
            SafeRelease(ref TexY444);
        }

        public void Dispose()
        {
            MainDecoder?.Dispose();
            MainDecoder = null;
            AuxDecoder?.Dispose();
            AuxDecoder = null;
            HevcDecoder?.Dispose();
            HevcDecoder = null;

            MainNv12.Dispose();
            AuxNv12.Dispose();
            HevcNv12.Dispose();
            FreeYuv444();

            SafeRelease(ref TexMoveScratch);
            SafeRelease(ref SrvBgra);
            SafeRelease(ref RtvBgra);
            SafeRelease(ref TexBgra);
            CpuMirror = null;
        }
    }

    private struct CacheSlot
    {
        public bool Occupied;
        public ulong CacheKey;
        public ushort Width;
        public ushort Height;
        public void* Texture;
        public byte[]? CpuPixels;

        public void Release()
        {
            SafeRelease(ref Texture);
            CpuPixels = null;
            Occupied = false;
            CacheKey = 0;
            Width = 0;
            Height = 0;
        }
    }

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
    private bool _hasMappedSurface => _mappings.Count != 0;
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
        Action[]? dummyCbs = null;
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
            if (_hasMappedSurface)
            {
                PublishOutputLocked((ulong)Environment.TickCount64, out dummyCbs, out wakeCpu, out gpuReadyDims);
                notifyImmediate = _pool.IsReadyForTake;
            }
        }

        if (gpuReadyDims is { } size) _onGpuOutputDimensionsReady?.Invoke(size.W, size.H);
        if (wakeCpu) _signalDispatcher();
        if (dummyCbs is not null) InvokeCallbacksSafely(dummyCbs);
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
            if (closedAll && _hasMappedSurface)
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
            if (!_disposed && _hasMappedSurface && !_awaitingFullResizeFrame)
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

    public void SetConfirmedCaps(uint version, uint flags, bool switching = false)
    {
        lock (_lock)
        {
            _activeHevc = false;
            if (switching) _softwareCodecs?.OnQualityConfirmed();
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

    public bool ResetGraphics(int width, int height, ulong nowMs)
    {
        if (!IsValidSurfaceSize(width, height))
            return false;

        lock (_lock)
        {
            if (_disposed)
                return false;

            FreeAllSurfacesLocked();
            bool hadPublishedFrame = _pool.CurrentSequence > 0 || _totalFramesDecoded > 0;
            _activeHevc = false;
            _outputWidth = width;
            _outputHeight = height;
            _inFrame = false;
            _awaitingFullResizeFrame = hadPublishedFrame;
            _resizeDeferredPending = false;
            if (hadPublishedFrame)
                _resizeGateStartMs = nowMs;

            // RESETGRAPHICS replaces surfaces. The next ClearCodec band can still
            // reference slots numbered from the preceding desktop.
            _softwareCodecs?.ResetCodecs(resetClearCodec: false);
            return true;
        }
    }

    public bool CreateSurface(ushort surfaceId, int width, int height, GfxSurfacePixelFormat pixelFormat)
    {
        if (!IsValidSurfaceSize(width, height))
            return false;

        long bytes = BgraBytes(width, height);
        lock (_lock)
        {
            if (_disposed)
                return false;

            GfxSurface? existing = FindSurfaceLocked(surfaceId);
            long replaced = existing is not null ? BgraBytes(existing.Width, existing.Height) : 0;
            if ((existing is null && _surfaces.Count >= HvRdpLimits.MaxGfxSurfaces) ||
                _surfaceBytes - replaced + _cacheBytes + bytes > HvRdpLimits.MaxTotalSurfaceBytes)
            {
                return false;
            }

            if (existing is not null)
            {
                _surfaceBytes -= replaced;
                _softwareCodecs?.DeleteSurfaceContext(existing.SurfaceId);
                _ = _surfaces.Remove(existing);
                UnmapLocked(existing);
                existing.Dispose();
            }

            var s = new GfxSurface
            {
                SurfaceId = surfaceId,
                Width = width,
                Height = height,
                PixelFormat = pixelFormat,
            };

            if (_isHardwareD3D11)
            {
                D3D11_TEXTURE2D_DESC td = new()
                {
                    Width = (uint)width,
                    Height = (uint)height,
                    MipLevels = 1,
                    ArraySize = 1,
                    Format = DXGI_FORMAT_B8G8R8A8_UNORM,
                    SampleDesc = new DXGI_SAMPLE_DESC { Count = 1, Quality = 0 },
                    Usage = D3D11_USAGE_DEFAULT,
                    BindFlags = D3D11_BIND_RENDER_TARGET | D3D11_BIND_SHADER_RESOURCE,
                    CPUAccessFlags = 0,
                    MiscFlags = 0,
                };

                if (Failed(Device_CreateTexture2D(_dev, in td, out s.TexBgra)) || s.TexBgra == null ||
                    Failed(Device_CreateRenderTargetView(_dev, s.TexBgra, out s.RtvBgra)) || s.RtvBgra == null)
                {
                    s.Dispose();
                    return false;
                }

                Context_ClearRenderTargetView(_ctx, s.RtvBgra, 0.0f, 0.0f, 0.0f, 1.0f);
            }
            else
            {
                s.CpuStride = width * 4;
                s.CpuMirror = new byte[s.CpuStride * height];
                ForceOpaqueAlpha(s.CpuMirror, s.CpuStride, new HvRdpRect(0, 0, width, height));
            }

            _softwareCodecs?.CreateSurfaceContext(surfaceId, width, height);
            _surfaceBytes += bytes;
            _surfaces.Add(s);
            return true;
        }
    }

    internal void DeleteEncodingContext(ushort surfaceId, uint contextId)
    {
        lock (_lock) _softwareCodecs?.DeleteEncodingContext(surfaceId, contextId);
    }

    public void DeleteSurface(ushort surfaceId)
    {
        lock (_lock)
        {
            if (_disposed)
                return;

            _softwareCodecs?.DeleteSurfaceContext(surfaceId);

            for (int i = 0; i < _surfaces.Count; i++)
            {
                if (_surfaces[i].SurfaceId == surfaceId)
                {
                    GfxSurface victim = _surfaces[i];
                    _surfaceBytes -= BgraBytes(victim.Width, victim.Height);
                    _surfaces.RemoveAt(i);
                    UnmapLocked(victim);
                    victim.Dispose();
                    break;
                }
            }
        }
    }

    public void StartFrame(uint timestamp, uint frameId)
    {
        _ = timestamp;
        lock (_lock)
        {
            _inFrame = true;
            _activeFrameId = frameId;
        }
    }

    public uint EndFrame(uint frameId, ulong nowMs)
    {
        _ = frameId;
        Action[]? gpuCallbacks = null;
        bool wakeCpu = false;
        (int W, int H)? gpuDims = null;
        uint totalDecoded;

        lock (_lock)
        {
            _inFrame = false;
            totalDecoded = ++_totalFramesDecoded;
            if (!_disposed)
                PublishOutputLocked(nowMs, out gpuCallbacks, out wakeCpu, out gpuDims);
        }

        if (gpuDims.HasValue)
            _onGpuOutputDimensionsReady?.Invoke(gpuDims.Value.W, gpuDims.Value.H);
        if (wakeCpu)
            _signalDispatcher();
        if (gpuCallbacks is not null)
            InvokeCallbacksSafely(gpuCallbacks);

        return totalDecoded;
    }

    public void SolidFill(ushort surfaceId, byte b, byte g, byte r, ReadOnlySpan<HvRdpRect> rects)
    {
        if (rects.IsEmpty)
            return;

        lock (_lock)
        {
            if (_disposed)
                return;

            GfxSurface? s = FindSurfaceLocked(surfaceId);
            if (s is null)
                return;

            uint packed = 0xFF000000u | ((uint)r << 16) | ((uint)g << 8) | b;

            if (_isHardwareD3D11)
            {
                void* rtv = s.RtvBgra;
                DrawShaderBegin(_psSolidFill, 1, &rtv, 0, null, (uint)s.Width, (uint)s.Height);
                for (int i = 0; i < rects.Length; i++)
                {
                    if (!CheckedRect.TryClamp(rects[i].Left, rects[i].Top, rects[i].Right, rects[i].Bottom, s.Width, s.Height, out HvRdpRect cr))
                        continue;

                    DrawShaderQuad(cr, (uint)s.Width, (uint)s.Height, 0, packed);
                    s.MarkGpuAhead(cr);
                    s.RecordDirty(cr);
                }
                DrawShaderEnd();
            }
            else if (s.CpuMirror is not null)
            {
                for (int i = 0; i < rects.Length; i++)
                {
                    if (!CheckedRect.TryClamp(rects[i].Left, rects[i].Top, rects[i].Right, rects[i].Bottom, s.Width, s.Height, out HvRdpRect cr))
                        continue;

                    for (int y = cr.Top; y < cr.Bottom; y++)
                    {
                        Span<uint> row = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(
                            s.CpuMirror.AsSpan(y * s.CpuStride + cr.Left * 4, cr.Width * 4));
                        row.Fill(packed);
                    }
                    s.RecordDirty(cr);
                }
            }
        }
    }

    public void SurfaceToSurface(ushort srcSurfaceId, ushort dstSurfaceId, HvRdpRect srcRect, ReadOnlySpan<(int X, int Y)> destPoints)
    {
        if (srcRect.IsEmpty || destPoints.IsEmpty)
            return;

        lock (_lock)
        {
            if (_disposed)
                return;

            GfxSurface? src = FindSurfaceLocked(srcSurfaceId);
            GfxSurface? dst = FindSurfaceLocked(dstSurfaceId);
            if (src is null || dst is null)
                return;

            if (!CheckedRect.TryClamp(srcRect.Left, srcRect.Top, srcRect.Right, srcRect.Bottom, src.Width, src.Height, out HvRdpRect clampedSrc))
                return;

            int sl = clampedSrc.Left;
            int st = clampedSrc.Top;
            int sr = clampedSrc.Right;
            int sb = clampedSrc.Bottom;
            int copyW = clampedSrc.Width;
            int copyH = clampedSrc.Height;

            bool anyOverlap = false;
            if (ReferenceEquals(src, dst))
            {
                for (int i = 0; i < destPoints.Length; i++)
                {
                    var (dx, dy) = destPoints[i];
                    if (dx < 0 || dy < 0 || dx >= dst.Width || dy >= dst.Height)
                        continue;
                    int cw = Math.Min(copyW, dst.Width - dx);
                    int ch = Math.Min(copyH, dst.Height - dy);
                    if (cw > 0 && ch > 0 && dx < sr && (dx + cw) > sl && dy < sb && (dy + ch) > st)
                    {
                        anyOverlap = true;
                        break;
                    }
                }
            }

            if (_isHardwareD3D11)
            {
                if (anyOverlap && dst.TexMoveScratch == null)
                {
                    D3D11_TEXTURE2D_DESC td = new()
                    {
                        Width = (uint)dst.Width,
                        Height = (uint)dst.Height,
                        MipLevels = 1,
                        ArraySize = 1,
                        Format = DXGI_FORMAT_B8G8R8A8_UNORM,
                        SampleDesc = new DXGI_SAMPLE_DESC { Count = 1, Quality = 0 },
                        Usage = D3D11_USAGE_DEFAULT,
                        BindFlags = D3D11_BIND_SHADER_RESOURCE,
                        CPUAccessFlags = 0,
                        MiscFlags = 0,
                    };
                    _ = Device_CreateTexture2D(_dev, in td, out dst.TexMoveScratch);
                }

                if (anyOverlap && dst.TexMoveScratch == null)
                {
                    if (!EnsureCpuMirrorLocked(src, clampedSrc, syncExisting: true))
                        throw new HvRdpProtocolException(HvRdpErrorCode.CodecError, "Unable to stage overlapping surface copy.");
                    goto CpuCopy;
                }
                bool useScratch = anyOverlap;
                if (useScratch)
                {
                    D3D11_BOX fullBox = new() { Left = (uint)sl, Top = (uint)st, Front = 0, Right = (uint)sr, Bottom = (uint)sb, Back = 1 };
                    Context_CopySubresourceRegion(_ctx, dst.TexMoveScratch, 0, 0, 0, 0, src.TexBgra, 0, &fullBox);
                }

                for (int i = 0; i < destPoints.Length; i++)
                {
                    var (dx, dy) = destPoints[i];
                    if (dx < 0 || dy < 0 || dx >= dst.Width || dy >= dst.Height)
                        continue;
                    int cw = Math.Min(copyW, dst.Width - dx);
                    int ch = Math.Min(copyH, dst.Height - dy);
                    if (cw <= 0 || ch <= 0)
                        continue;

                    if (useScratch)
                    {
                        D3D11_BOX tbox = new() { Left = 0, Top = 0, Front = 0, Right = (uint)cw, Bottom = (uint)ch, Back = 1 };
                        Context_CopySubresourceRegion(_ctx, dst.TexBgra, 0, (uint)dx, (uint)dy, 0, dst.TexMoveScratch, 0, &tbox);
                    }
                    else
                    {
                        D3D11_BOX sbox = new() { Left = (uint)sl, Top = (uint)st, Front = 0, Right = (uint)(sl + cw), Bottom = (uint)(st + ch), Back = 1 };
                        Context_CopySubresourceRegion(_ctx, dst.TexBgra, 0, (uint)dx, (uint)dy, 0, src.TexBgra, 0, &sbox);
                    }

                    var drect = new HvRdpRect(dx, dy, dx + cw, dy + ch);
                    dst.MarkGpuAhead(drect);
                    dst.RecordDirty(drect);
                }
                return;
            }
        CpuCopy:
            if (src.CpuMirror is not null && dst.CpuMirror is not null)
            {
                int scratchStride = copyW * 4;
                byte[] scratch = new byte[scratchStride * copyH];
                for (int y = 0; y < copyH; y++)
                {
                    src.CpuMirror.AsSpan((st + y) * src.CpuStride + sl * 4, scratchStride)
                        .CopyTo(scratch.AsSpan(y * scratchStride, scratchStride));
                }

                for (int i = 0; i < destPoints.Length; i++)
                {
                    var (dx, dy) = destPoints[i];
                    if (dx < 0 || dy < 0 || dx >= dst.Width || dy >= dst.Height)
                        continue;
                    int cw = Math.Min(copyW, dst.Width - dx);
                    int ch = Math.Min(copyH, dst.Height - dy);
                    if (cw <= 0 || ch <= 0)
                        continue;

                    int rowBytes = cw * 4;
                    for (int y = 0; y < ch; y++)
                    {
                        scratch.AsSpan(y * scratchStride, rowBytes)
                            .CopyTo(dst.CpuMirror.AsSpan((dy + y) * dst.CpuStride + dx * 4, rowBytes));
                    }

                    var written = new HvRdpRect(dx, dy, dx + cw, dy + ch);
                    UploadCpuRectLocked(dst, written);
                    dst.RecordDirty(written);
                }
            }
        }
    }

    public bool SurfaceToCache(ushort surfaceId, ulong cacheKey, ushort cacheSlot, HvRdpRect srcRect)
    {
        if (cacheSlot >= HvRdpLimits.MaxBitmapCacheSlots || srcRect.IsEmpty)
            return false;

        lock (_lock)
        {
            if (_disposed)
                return false;

            GfxSurface? s = FindSurfaceLocked(surfaceId);
            if (s is null)
                return true;

            if (!CheckedRect.TryClamp(srcRect.Left, srcRect.Top, srcRect.Right, srcRect.Bottom, s.Width, s.Height, out HvRdpRect clamped) ||
                clamped.Left != srcRect.Left || clamped.Top != srcRect.Top)
            {
                return true;
            }

            int w = clamped.Width;
            int h = clamped.Height;
            EnsureCacheSlotCapacityLocked(cacheSlot);

            ref CacheSlot cs = ref _cache[cacheSlot];
            bool needAlloc = _isHardwareD3D11
                ? (cs.Texture == null || cs.Width != w || cs.Height != h)
                : (cs.CpuPixels is null || cs.Width != w || cs.Height != h);

            if (needAlloc)
            {
                long bytes = BgraBytes(w, h);
                long replaced = BgraBytes(cs.Width, cs.Height);
                long cacheLimit = (_confirmedCapsFlags & RdpgfxCapsFlags.SmallCache) != 0
                    ? 16L * 1024L * 1024L
                    : 100L * 1024L * 1024L;

                if (_cacheBytes - replaced + bytes > cacheLimit ||
                    _surfaceBytes + _cacheBytes - replaced + bytes > HvRdpLimits.MaxTotalSurfaceBytes)
                {
                    return false;
                }

                _cacheBytes -= replaced;
                cs.Release();

                if (_isHardwareD3D11)
                {
                    D3D11_TEXTURE2D_DESC td = new()
                    {
                        Width = (uint)w,
                        Height = (uint)h,
                        MipLevels = 1,
                        ArraySize = 1,
                        Format = DXGI_FORMAT_B8G8R8A8_UNORM,
                        SampleDesc = new DXGI_SAMPLE_DESC { Count = 1, Quality = 0 },
                        Usage = D3D11_USAGE_DEFAULT,
                        BindFlags = D3D11_BIND_SHADER_RESOURCE,
                        CPUAccessFlags = 0,
                        MiscFlags = 0,
                    };

                    if (Failed(Device_CreateTexture2D(_dev, in td, out cs.Texture)) || cs.Texture == null)
                        return false;
                }
                else
                {
                    cs.CpuPixels = new byte[w * h * 4];
                }

                _cacheBytes += bytes;
                cs.Width = (ushort)w;
                cs.Height = (ushort)h;
            }

            if (_isHardwareD3D11 && cs.Texture != null)
            {
                D3D11_BOX sbox = new()
                {
                    Left = (uint)clamped.Left,
                    Top = (uint)clamped.Top,
                    Front = 0,
                    Right = (uint)(clamped.Left + w),
                    Bottom = (uint)(clamped.Top + h),
                    Back = 1,
                };
                Context_CopySubresourceRegion(_ctx, cs.Texture, 0, 0, 0, 0, s.TexBgra, 0, &sbox);
                cs.CacheKey = cacheKey;
                cs.Occupied = true;
            }
            else if (!_isHardwareD3D11 && cs.CpuPixels is not null && s.CpuMirror is not null)
            {
                int rowBytes = w * 4;
                for (int y = 0; y < h; y++)
                {
                    s.CpuMirror.AsSpan((clamped.Top + y) * s.CpuStride + clamped.Left * 4, rowBytes)
                        .CopyTo(cs.CpuPixels.AsSpan(y * rowBytes, rowBytes));
                }
                cs.CacheKey = cacheKey;
                cs.Occupied = true;
            }

            return true;
        }
    }

    public void CacheToSurface(ushort cacheSlot, ushort surfaceId, ReadOnlySpan<(int X, int Y)> destPoints)
    {
        if (destPoints.IsEmpty)
            return;

        lock (_lock)
        {
            if (_disposed || cacheSlot >= _cache.Length)
                return;

            GfxSurface? dst = FindSurfaceLocked(surfaceId);
            ref CacheSlot cs = ref _cache[cacheSlot];
            if (dst is null || !cs.Occupied)
                return;

            for (int i = 0; i < destPoints.Length; i++)
            {
                var (dx, dy) = destPoints[i];
                if (dx < 0 || dy < 0 || dx >= dst.Width || dy >= dst.Height)
                    continue;

                int cw = Math.Min(cs.Width, dst.Width - dx);
                int ch = Math.Min(cs.Height, dst.Height - dy);
                if (cw <= 0 || ch <= 0)
                    continue;

                if (_isHardwareD3D11 && cs.Texture != null)
                {
                    D3D11_BOX sbox = new() { Left = 0, Top = 0, Front = 0, Right = (uint)cw, Bottom = (uint)ch, Back = 1 };
                    Context_CopySubresourceRegion(_ctx, dst.TexBgra, 0, (uint)dx, (uint)dy, 0, cs.Texture, 0, &sbox);
                    var drect = new HvRdpRect(dx, dy, dx + cw, dy + ch);
                    dst.MarkGpuAhead(drect);
                    dst.RecordDirty(drect);
                }
                else if (!_isHardwareD3D11 && cs.CpuPixels is not null && dst.CpuMirror is not null)
                {
                    int srcStride = cs.Width * 4;
                    int rowBytes = cw * 4;
                    for (int y = 0; y < ch; y++)
                    {
                        cs.CpuPixels.AsSpan(y * srcStride, rowBytes)
                            .CopyTo(dst.CpuMirror.AsSpan((dy + y) * dst.CpuStride + dx * 4, rowBytes));
                    }
                    dst.RecordDirty(new HvRdpRect(dx, dy, dx + cw, dy + ch));
                }
            }
        }
    }

    public void EvictCacheEntry(ushort cacheSlot)
    {
        lock (_lock)
        {
            if (_disposed || cacheSlot >= _cache.Length)
                return;

            ref CacheSlot cs = ref _cache[cacheSlot];
            _cacheBytes -= BgraBytes(cs.Width, cs.Height);
            cs.Release();
        }
    }

    public void WireToSurfaceUncompressed(ushort surfaceId, GfxSurfacePixelFormat format, HvRdpRect destRect, ReadOnlySpan<byte> bitmapData)
    {
        _activeHevc = false;
        _recordCodecMask(RdpgfxObservedCodecBits.Uncompressed);
        if (bitmapData.IsEmpty || destRect.IsEmpty)
            return;

        lock (_lock)
        {
            if (_disposed)
                return;

            GfxSurface? s = FindSurfaceLocked(surfaceId);
            if (s is null)
                return;

            if (!CheckedRect.TryClamp(destRect.Left, destRect.Top, destRect.Right, destRect.Bottom, s.Width, s.Height, out HvRdpRect cr))
                return;

            int cmdWidth = destRect.Width;
            int cmdHeight = destRect.Height;
            int copyW = cr.Width;
            int copyH = cr.Height;
            long srcStride = (long)cmdWidth * 4L;
            if (cmdWidth < copyW || cmdHeight < copyH || srcStride > int.MaxValue || bitmapData.Length < copyH * srcStride)
                return;

            if (!EnsureCpuMirrorLocked(s, cr, syncExisting: false) || s.CpuMirror is null)
                return;

            int srcStride32 = (int)srcStride;
            int rowBytes = copyW * 4;
            int offX = cr.Left - destRect.Left;
            int offY = cr.Top - destRect.Top;

            for (int y = 0; y < copyH; y++)
            {
                bitmapData.Slice((offY + y) * srcStride32 + offX * 4, rowBytes)
                    .CopyTo(s.CpuMirror.AsSpan((cr.Top + y) * s.CpuStride + cr.Left * 4, rowBytes));
            }

            if (format == GfxSurfacePixelFormat.Xrgb8888 || s.PixelFormat == GfxSurfacePixelFormat.Xrgb8888)
                ForceOpaqueAlpha(s.CpuMirror, s.CpuStride, cr);

            UploadCpuRectLocked(s, cr);
            s.RecordDirty(cr);
        }
    }

    public void WireToSurfaceAvc420(ushort surfaceId, ReadOnlySpan<HvRdpRect> regionRects, ReadOnlySpan<byte> annexB)
    {
        _activeHevc = false;
        _recordCodecMask(RdpgfxObservedCodecBits.Avc420);
        if (!_isHardwareD3D11 || annexB.IsEmpty)
            return;

        lock (_lock)
        {
            if (_disposed)
                return;

            GfxSurface? s = FindSurfaceLocked(surfaceId);
            if (s is null)
                return;

            s.MainDecoder ??= new DxgiVideoMftDecoder();
            int dec = s.MainDecoder.DecodeH264ToNv12(_dev, _ctx, _dxgiMgr, ref s.MainNv12, (uint)s.Width, (uint)s.Height, annexB);
            s.MainDecoder.CheckDecodeResult(dec);
            if (dec > 0 && s.MainNv12.SrvY != null && s.MainNv12.SrvUV != null && !regionRects.IsEmpty)
            {
                void** srvs = stackalloc void*[2] { s.MainNv12.SrvY, s.MainNv12.SrvUV };
                void* rtv = s.RtvBgra;
                int mw = Math.Min(s.Width, (int)s.MainNv12.Width);
                int mh = Math.Min(s.Height, (int)s.MainNv12.Height);

                DrawShaderBegin(_psAvc420, 1, &rtv, 2, srvs, (uint)s.Width, (uint)s.Height);
                BindSampling((uint)s.Width, (uint)s.Height, 0, 0);
                for (int i = 0; i < regionRects.Length; i++)
                {
                    if (!CheckedRect.TryClamp(regionRects[i].Left, regionRects[i].Top, regionRects[i].Right, regionRects[i].Bottom, mw, mh, out HvRdpRect cr))
                        continue;

                    DrawShaderQuad(cr, (uint)s.Width, (uint)s.Height, 0, 0);
                    s.MarkGpuAhead(cr);
                    s.RecordDirty(cr);
                }
                DrawShaderEnd();
            }
        }
    }

    public void WireToSurfaceHevc420(ushort surfaceId, ReadOnlySpan<HvRdpRect> regionRects, ReadOnlySpan<byte> annexB)
    {
        _activeHevc = false;
        _recordCodecMask(RdpgfxObservedCodecBits.Hevc420);
        if (!_isHardwareD3D11 || annexB.IsEmpty)
            return;

        lock (_lock)
        {
            if (_disposed)
                return;

            GfxSurface? s = FindSurfaceLocked(surfaceId);
            if (s is null)
                return;

            s.HevcDecoder ??= new DxgiVideoMftDecoder();
            int dec = s.HevcDecoder.DecodeHevcToNv12(_dev, _ctx, _dxgiMgr, ref s.HevcNv12, (uint)s.Width, (uint)s.Height, annexB);
            s.HevcDecoder.CheckDecodeResult(dec);
            if (dec > 0 && s.HevcNv12.SrvY != null && s.HevcNv12.SrvUV != null && !regionRects.IsEmpty)
            {
                void** srvs = stackalloc void*[2] { s.HevcNv12.SrvY, s.HevcNv12.SrvUV };
                void* rtv = s.RtvBgra;
                int mw = Math.Min(s.Width, (int)s.HevcNv12.Width);
                int mh = Math.Min(s.Height, (int)s.HevcNv12.Height);

                DrawShaderBegin(_psAvc420, 1, &rtv, 2, srvs, (uint)s.Width, (uint)s.Height);
                BindSampling((uint)s.Width, (uint)s.Height, 0, 0);
                for (int i = 0; i < regionRects.Length; i++)
                {
                    if (!CheckedRect.TryClamp(regionRects[i].Left, regionRects[i].Top, regionRects[i].Right, regionRects[i].Bottom, mw, mh, out HvRdpRect cr))
                        continue;

                    DrawShaderQuad(cr, (uint)s.Width, (uint)s.Height, 0, 0);
                    s.MarkGpuAhead(cr);
                    _activeHevc = _confirmedCapsVersion >= RdpgfxCapVersions.V112 &&
                        (_confirmedCapsFlags & RdpgfxCapsFlags.HevcEnable) != 0;
                    s.RecordDirty(cr);
                }
                DrawShaderEnd();
            }
        }
    }

    // 实测 AVC444 v1 的两路更新可共用一条 H.264 参考帧序列。首个辅助包
    // 只有非 IDR 切片时，空解码器既没有参数集也没有历史参考帧。
    internal static bool ContinuesPrimarySequence(ReadOnlySpan<byte> payload)
    {
        while (payload.Length >= 5)
        {
            int offset = payload.IndexOf("\0\0\x01"u8);
            if (offset < 0 || offset > payload.Length - 5)
                return false;
            byte header = payload[offset + 3];
            if ((header & 0x80) != 0)
                return false;
            int kind = header & 31;
            if (kind is not (6 or 9))
                return kind == 1;
            payload = payload[(offset + 4)..];
        }
        return false;
    }

    internal static bool SharedAuxiliary(ref bool? shared, bool isV2, bool hasMain, ReadOnlySpan<byte> stream)
    {
        if (isV2) return false;
        return shared ??= hasMain && ContinuesPrimarySequence(stream);
    }

    internal static uint AuxiliaryWidth(uint surfaceWidth, uint textureWidth) =>
        Math.Min((surfaceWidth + 15u) & ~15u, textureWidth);

    public void WireToSurfaceAvc444(
        ushort surfaceId,
        bool isV2,
        byte lc,
        ReadOnlySpan<HvRdpRect> rects0,
        ReadOnlySpan<byte> stream0,
        ReadOnlySpan<HvRdpRect> rects1,
        ReadOnlySpan<byte> stream1)
    {
        _activeHevc = false;
        _recordCodecMask(RdpgfxObservedCodecBits.Avc444);
        if (!_isHardwareD3D11)
            return;

        lock (_lock)
        {
            if (_disposed)
                return;

            GfxSurface? s = FindSurfaceLocked(surfaceId);
            if (s is null || !EnsureSurfaceYuv444Locked(s))
                return;

            int decMain = 0;
            int decAux = 0;

            if (lc is 0 or 1 && !stream0.IsEmpty)
            {
                s.MainDecoder ??= new DxgiVideoMftDecoder();
                decMain = s.MainDecoder.DecodeH264ToNv12(_dev, _ctx, _dxgiMgr, ref s.MainNv12, (uint)s.Width, (uint)s.Height, stream0);
                s.MainDecoder.CheckDecodeResult(decMain);
            }

            ReadOnlySpan<HvRdpRect> auxRects = lc == 0 ? rects1 : rects0;
            ReadOnlySpan<byte> auxStream = lc == 0 ? stream1 : stream0;
            if (lc is 0 or 2 && !auxStream.IsEmpty)
            {
                // 只共享解码历史。两份 NV12 输出保持独立，避免同一更新内互相覆盖。
                var decoder = SharedAuxiliary(ref s.SharedV1Stream, isV2, s.MainDecoder != null, auxStream)
                    ? s.MainDecoder!
                    : (s.AuxDecoder ??= new DxgiVideoMftDecoder());
                decAux = decoder.DecodeH264ToNv12(_dev, _ctx, _dxgiMgr, ref s.AuxNv12, (uint)s.Width, (uint)s.Height, auxStream);
                decoder.CheckDecodeResult(decAux);
            }

            bool haveMain = decMain > 0 && s.MainNv12.SrvY != null && s.MainNv12.SrvUV != null;
            bool haveAux = decAux > 0 && s.AuxNv12.SrvY != null && s.AuxNv12.SrvUV != null;

            if (haveMain && !rects0.IsEmpty)
            {
                void** rtvs = stackalloc void*[3] { s.RtvY444, s.RtvU444, s.RtvV444 };
                void** srvs = stackalloc void*[2] { s.MainNv12.SrvY, s.MainNv12.SrvUV };
                int mw = Math.Min(s.Width, (int)s.MainNv12.Width);
                int mh = Math.Min(s.Height, (int)s.MainNv12.Height);

                DrawShaderBegin(_psAvc444Luma, 3, rtvs, 2, srvs, (uint)s.Width, (uint)s.Height);
                BindSampling((uint)s.Width, (uint)s.Height, 0, 0);
                for (int i = 0; i < rects0.Length; i++)
                {
                    if (CheckedRect.TryClamp(rects0[i].Left, rects0[i].Top, rects0[i].Right, rects0[i].Bottom, mw, mh, out HvRdpRect cr))
                        DrawShaderQuad(cr, (uint)s.Width, (uint)s.Height, 0, 0);
                }
                DrawShaderEnd();
            }

            if (haveAux && !auxRects.IsEmpty)
            {
                // Inverse averaging reads the other three samples of a 2x2 cell.
                // If a cell straddles a dirty edge, finish the main image before
                // replacing its chroma. Only paint the exact auxiliary rectangles.
                if (haveMain)
                {
                    foreach (var r in auxRects)
                    {
                        if (((r.Left | r.Top | r.Right | r.Bottom) & 1) == 0) continue;
                        DrawAvc444Bgra(s, rects0, []);
                        haveMain = false;
                        break;
                    }
                }
                void** rtvs2 = stackalloc void*[2] { s.RtvU444, s.RtvV444 };
                void** srvs2 = stackalloc void*[2] { s.AuxNv12.SrvY, s.AuxNv12.SrvUV };
                int aw = Math.Min(s.Width, (int)s.AuxNv12.Width);
                int ah = Math.Min(s.Height, (int)s.AuxNv12.Height);
                uint alignedW = AuxiliaryWidth((uint)s.Width, s.AuxNv12.Width);

                if (isV2)
                {
                    DrawShaderBegin(_psAvc444ChromaV2, 2, rtvs2, 2, srvs2, (uint)s.Width, (uint)s.Height);
                    BindSampling((uint)s.Width, (uint)s.Height, alignedW, 0);
                    for (int i = 0; i < auxRects.Length; i++)
                    {
                        if (CheckedRect.TryClamp(auxRects[i].Left, auxRects[i].Top, auxRects[i].Right, auxRects[i].Bottom, aw, ah, out HvRdpRect cr))
                            DrawShaderQuad(ChromaFootprint(cr, aw, ah), (uint)s.Width, (uint)s.Height, alignedW, 0);
                    }
                    DrawShaderEnd();
                }
                else
                {
                    void* rtvU = s.RtvU444;
                    for (int i = 0; i < auxRects.Length; i++)
                    {
                        if (!CheckedRect.TryClamp(auxRects[i].Left, auxRects[i].Top, auxRects[i].Right, auxRects[i].Bottom, aw, ah, out HvRdpRect cr))
                            continue;

                        cr = ChromaFootprint(cr, aw, ah);
                        DrawChromaV1Rect(2, rtvs2, srvs2, cr, (uint)s.Width, (uint)s.Height, alignedW, 0, s.AuxNv12.Height);
                        if (cr.Bottom > (s.Height & ~15))
                            DrawChromaV1Rect(1, &rtvU, srvs2, cr, (uint)s.Width, (uint)s.Height, alignedW, 1, s.AuxNv12.Height);
                    }
                }
            }

            if (haveMain || haveAux)
                DrawAvc444Bgra(s, haveMain ? rects0 : [], haveAux ? auxRects : []);
        }
    }

    private static HvRdpRect ChromaFootprint(HvRdpRect r, int width, int height) =>
        new(r.Left, r.Top, Math.Min(width, (r.Right + 1) & ~1), Math.Min(height, (r.Bottom + 1) & ~1));

    private void DrawAvc444Bgra(GfxSurface s, ReadOnlySpan<HvRdpRect> main, ReadOnlySpan<HvRdpRect> auxiliary)
    {
        void** yuvSrvs = stackalloc void*[3] { s.SrvY444, s.SrvU444, s.SrvV444 };
        void* rtvBgra = s.RtvBgra;
        DrawShaderBegin(_psAvc444ToBgra, 1, &rtvBgra, 3, yuvSrvs, (uint)s.Width, (uint)s.Height);
        BindSampling((uint)s.Width, (uint)s.Height, 0, 0);
        int compareBudget = 256;
        for (int i = 0; i < main.Length + auxiliary.Length; i++)
        {
            var rect = i < main.Length ? main[i] : auxiliary[i - main.Length];
            if (!CheckedRect.TryClamp(rect.Left, rect.Top, rect.Right, rect.Bottom, s.Width, s.Height, out var cr))
                continue;
            bool covered = false;
            if (i >= main.Length)
            {
                for (int j = 0; j < main.Length && compareBudget > 0; j++)
                {
                    compareBudget--;
                    if (main[j].Contains(cr)) { covered = true; break; }
                }
            }
            if (covered) continue;
            DrawShaderQuad(cr, (uint)s.Width, (uint)s.Height, 0, 0);
            s.MarkGpuAhead(cr);
            s.RecordDirty(cr);
        }
        DrawShaderEnd();
    }

    // Windows can switch WIRE_TO_SURFACE_1 from AVC444v2 to NSCodec after a resize
    // and continue sending it on subsequent smaller surfaces.
    private void DecodeNsCodec(ushort id, HvRdpRect rect, GfxSurfacePixelFormat format, ReadOnlySpan<byte> data)
    {
        lock (_lock)
        {
            if (_disposed || FindSurfaceLocked(id) is not { } s ||
                !CheckedRect.TryClamp(rect.Left, rect.Top, rect.Right, rect.Bottom, s.Width, s.Height, out var clipped) ||
                !EnsureCpuMirrorLocked(s, clipped, format == GfxSurfacePixelFormat.Argb8888) || s.CpuMirror is null)
                return;

            // GFX NSCodec rows are top-down, unlike classic SurfaceBits.
            if (!_nsCodec.TryDecompress(data, rect.Width, rect.Height, s.CpuMirror, s.CpuStride,
                rect.Left, rect.Top, s.Width, s.Height, format == GfxSurfacePixelFormat.Argb8888, flipVertical: false))
                return;

            _recordCodecMask(RdpgfxObservedCodecBits.NsCodec);
            UploadCpuRectLocked(s, clipped);
            s.RecordDirty(clipped);
        }
    }

    public void WireToSurfaceSoftwareCodec(
        ushort surfaceId,
        ushort codecId,
        GfxSurfacePixelFormat format,
        HvRdpRect destRect,
        ReadOnlySpan<byte> data, uint contextId = 0)
    {
        _activeHevc = false;
        if (codecId == RdpgfxCodecIds.NsCodec)
        {
            DecodeNsCodec(surfaceId, destRect, format, data);
            return;
        }

        switch (codecId)
        {
            case RdpgfxCodecIds.ClearCodec:
                _recordCodecMask(RdpgfxObservedCodecBits.ClearCodec);
                break;
            case RdpgfxCodecIds.CaProgressive:
            case RdpgfxCodecIds.CaProgressiveV2:
                _recordCodecMask(RdpgfxObservedCodecBits.Progressive);
                break;
            case RdpgfxCodecIds.Planar:
                _recordCodecMask(RdpgfxObservedCodecBits.Planar);
                break;
            case RdpgfxCodecIds.CaVideo:
                _recordCodecMask(RdpgfxObservedCodecBits.CaVideo);
                break;
        }

        if (_softwareCodecs is null || data.IsEmpty)
            return;

        lock (_lock)
        {
            if (_disposed)
                return;

            GfxSurface? s = FindSurfaceLocked(surfaceId);
            if (s is null)
                return;

            switch (codecId)
            {
                case RdpgfxCodecIds.ClearCodec:
                {
                    if (!CheckedRect.TryClamp(destRect.Left, destRect.Top, destRect.Right, destRect.Bottom, s.Width, s.Height, out HvRdpRect cr))
                        return;

                    bool syncExisting = format == GfxSurfacePixelFormat.Argb8888 ||
                        _softwareCodecs.ClearCodecNeedsExistingPixels(data, destRect.Width, destRect.Height, cr);
                    if (!EnsureCpuMirrorLocked(s, cr, syncExisting) || s.CpuMirror is null)
                        return;

                    if (_softwareCodecs.TryDecodeClearCodec(data, destRect.Width, destRect.Height, s.CpuMirror, s.CpuStride, format, cr.Left, cr.Top, s.Width, s.Height))
                    {
                        UploadCpuRectLocked(s, cr);
                        s.RecordDirty(cr);
                    }
                    else
                    {
                        s.MarkGpuAhead(cr);
                    }
                    break;
                }

                case RdpgfxCodecIds.CaProgressive:
                case RdpgfxCodecIds.CaProgressiveV2:
                {
                    if (destRect.Left >= s.Width || destRect.Top >= s.Height)
                        return;

                    var fullR = new HvRdpRect(0, 0, s.Width, s.Height);
                    if (!EnsureCpuMirrorLocked(s, fullR, syncExisting: true) || s.CpuMirror is null)
                        return;

                    var invalid = new Region16();
                    if (_softwareCodecs.TryDecodeProgressive(
                        surfaceId,
                        _activeFrameId,
                        isV2: codecId == RdpgfxCodecIds.CaProgressiveV2,
                        data,
                        s.CpuMirror,
                        s.CpuStride,
                        format,
                        s.Width,
                        s.Height,
                        destRect.Left,
                        destRect.Top,
                            invalid, contextId))
                    {
                        UploadRegion16Locked(s, invalid);
                    }
                    else
                    {
                        s.MarkGpuAhead(fullR);
                    }
                    break;
                }

                case RdpgfxCodecIds.Planar:
                {
                    if (!CheckedRect.TryClamp(destRect.Left, destRect.Top, destRect.Right, destRect.Bottom, s.Width, s.Height, out HvRdpRect cr))
                        return;

                    bool syncExisting = format == GfxSurfacePixelFormat.Argb8888;
                    if (!EnsureCpuMirrorLocked(s, cr, syncExisting) || s.CpuMirror is null)
                        return;

                    if (_softwareCodecs.TryDecodePlanar(data, destRect.Width, destRect.Height, s.CpuMirror, s.CpuStride, format, cr))
                    {
                        UploadCpuRectLocked(s, cr);
                        s.RecordDirty(cr);
                    }
                    else
                    {
                        s.MarkGpuAhead(cr);
                    }
                    break;
                }

                case RdpgfxCodecIds.CaVideo:
                {
                    if (!CheckedRect.TryClamp(destRect.Left, destRect.Top, destRect.Right, destRect.Bottom, s.Width, s.Height, out HvRdpRect cr))
                        return;

                    if (!EnsureCpuMirrorLocked(s, cr, syncExisting: true) || s.CpuMirror is null)
                        return;

                    var invalid = new Region16();
                    if (_softwareCodecs.TryDecodeRemoteFx(data, s.CpuMirror, s.CpuStride, format, s.Width, s.Height, destRect.Left, destRect.Top, invalid))
                        UploadRegion16Locked(s, invalid);
                    else
                        s.MarkGpuAhead(cr);
                    break;
                }
            }
        }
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

        if (gpuDims.HasValue)
            _onGpuOutputDimensionsReady?.Invoke(gpuDims.Value.W, gpuDims.Value.H);
        if (wakeCpu)
            _signalDispatcher();
        if (gpuCallbacks is not null)
            InvokeCallbacksSafely(gpuCallbacks);

        return waitMs;
    }

    /// <summary>
    /// Performs an on-demand GPU→CPU readback for <see cref="HvRdpSession.CaptureFrame"/> when GPU zero-copy is active,
    /// while holding the previous lit frame if the 800ms post-resize black-frame gate is still active.
    /// </summary>
    public bool SyncGpuToCpuIfNeeded(ulong nowMs)
    {
        Action[]? gpuCallbacks = null;
        bool wakeCpu = false;
        (int W, int H)? gpuDims = null;
        bool captured = false;

        lock (_lock)
        {
            if (_disposed)
                return false;

            if (_awaitingFullResizeFrame)
            {
                if (_resizeDeferredPending && nowMs >= _resizeGateStartMs &&
                    (nowMs - _resizeGateStartMs) >= HvRdpLimits.ResizeGateTimeoutMs)
                {
                    _resizeDeferredPending = false;
                    PublishOutputLocked(nowMs, out gpuCallbacks, out wakeCpu, out gpuDims);
                }

                if (_awaitingFullResizeFrame)
                    goto exit;
            }

            long seq = _pool.CurrentSequence;
            if (!_hasMappedSurface || _syncedCpuSeq == seq)
                goto exit;

            GfxSurface? s = GetActiveMappingLocked();
            if (s is not { HasContent: true })
                goto exit;

            captured = SubmitMappedFrameLocked(s);
            if (captured)
                _syncedCpuSeq = seq;
        }

    exit:
        if (gpuDims.HasValue)
            _onGpuOutputDimensionsReady?.Invoke(gpuDims.Value.W, gpuDims.Value.H);
        if (wakeCpu)
            _signalDispatcher();
        if (gpuCallbacks is not null)
            InvokeCallbacksSafely(gpuCallbacks);

        if (captured)
        {
            _ = _compositor.PromotePendingToFront();
            return true;
        }
        return false;
    }

    private void PublishOutputLocked(
        ulong nowMs,
        out Action[]? gpuCallbacks,
        out bool wakeCpu,
        out (int W, int H)? gpuDimsReady)
    {
        gpuCallbacks = null;
        wakeCpu = false;
        gpuDimsReady = null;

        if (!_hasMappedSurface)
            return;

        GfxSurface? s = GetActiveMappingLocked();
        if (s is not { HasContent: true })
            return;

        var (outW, outH) = GetMappingSizeLocked(s);
        if (!IsValidSurfaceSize(outW, outH))
            return;

        if (_awaitingFullResizeFrame)
        {
            ulong elapsed = nowMs >= _resizeGateStartMs ? (nowMs - _resizeGateStartMs) : 0;
            bool exactSurface = s.OriginX == 0 && s.OriginY == 0 && s.TargetWidth == outW && s.TargetHeight == outH;
            int tolX = s.SourceWidth / 10;
            int tolY = s.SourceHeight / 10;
            bool covered = exactSurface &&
                           s.PaintMinX <= tolX && s.PaintMaxX >= s.SourceWidth - tolX &&
                           s.PaintMinY <= tolY && s.PaintMaxY >= s.SourceHeight - tolY;
            bool ready = covered && !SurfaceLooksTransitionalBlackLocked(s);

            if (!ready && elapsed < HvRdpLimits.ResizeGateTimeoutMs)
            {
                _resizeDeferredPending = true;
                wakeCpu = true; // Wake session dispatcher so it sleeps at most remaining gate ms
                return;
            }

            _awaitingFullResizeFrame = false;
            _resizeDeferredPending = false;
            s.FrameDirtyFull = true;
        }

        if (_isHardwareD3D11)
        {
            _pool.GetDeliveryMode(outW, outH, out bool useGpu, out bool needsResize);
            if (useGpu)
            {
                void* texture = (!needsResize || _pool.Resize(_dev, outW, outH))
                    ? GetMappedTextureLocked(s, outW, outH) : null;
                if (texture != null && _pool.TryPublish(_ctx, texture, outW, outH, 0, 0, outW, outH, nowMs, out gpuCallbacks))
                {
                    ClearMappedDirtyLocked(s);
                    gpuDimsReady = (outW, outH);
                    return;
                }
                // A CPU publication supersedes any unconsumed handle.
                _pool.DiscardPendingFrame();
                s.FrameDirtyFull = true;
            }
        }

        // Keep the dirty-rectangle fast path for a direct desktop mapping.
        if (!HasMappedChangesLocked(s))
            return;

        if (s.FrameDirtyFull || !IsDirectMappingLocked(s, outW, outH))
        {
            if (SubmitMappedFrameLocked(s))
            {
                ClearMappedDirtyLocked(s);
                _syncedCpuSeq = _pool.AdvanceSequenceOnly();
                wakeCpu = true;
            }
            return;
        }

        int rcCount = s.FrameDirtyCount;
        Span<HvRdpRect> rects = stackalloc HvRdpRect[rcCount];
        s.FrameDirty.AsSpan(0, rcCount).CopyTo(rects);

        HvRdpRect bounds = rects[0];
        for (int i = 1; i < rcCount; i++)
            bounds = bounds.UnionBounds(rects[i]);

        if (EnsureCpuMirrorLocked(s, bounds, syncExisting: false) && s.CpuMirror is not null)
        {
            // Read the union once when it also covers all GPU-only pixels, including gaps.
            bool cover = s.GpuAheadValid && bounds.Contains(s.GpuAheadBox);
            bool readbackOk = true;
            if (cover) readbackOk = ReadbackRectToCpuLocked(s, bounds);
            else for (int i = 0; i < rcCount && readbackOk; i++)
                readbackOk = ReadbackRectToCpuLocked(s, rects[i]);

            if (readbackOk)
            {
                if (cover) s.GpuAheadValid = false;

                s.FrameDirtyCount = 0;
                s.FrameDirtyFull = false;
                _syncedCpuSeq = _pool.AdvanceSequenceOnly();
                if (_compositor.SubmitFrameRegions(s.CpuMirror.AsSpan(0, s.CpuStride * s.Height), s.Width, s.Height, s.CpuStride, bottomUp: false, rects, forceFull: false))
                    wakeCpu = true;
            }
        }
    }

    private bool SurfaceLooksTransitionalBlackLocked(GfxSurface s)
    {
        if (s.Width < 8 || s.Height < 8)
            return false;

        Span<int> xs =
        [
            s.Width / 6, (s.Width * 2) / 6,
            (s.Width * 4) / 6, (s.Width * 5) / 6,
            s.Width / 6, (s.Width * 2) / 6,
            (s.Width * 4) / 6, (s.Width * 5) / 6,
        ];
        Span<int> ys =
        [
            s.Height / 6, (s.Height * 2) / 6,
            s.Height / 6, (s.Height * 2) / 6,
            (s.Height * 4) / 6, (s.Height * 5) / 6,
            (s.Height * 4) / 6, (s.Height * 5) / 6,
        ];

        Span<bool> qLit = stackalloc bool[4];

        if (_isHardwareD3D11)
        {
            if (s.TexBgra == null)
                return false;

            if (_probeTex == null)
            {
                D3D11_TEXTURE2D_DESC td = new()
                {
                    Width = 8,
                    Height = 1,
                    MipLevels = 1,
                    ArraySize = 1,
                    Format = DXGI_FORMAT_B8G8R8A8_UNORM,
                    SampleDesc = new DXGI_SAMPLE_DESC { Count = 1, Quality = 0 },
                    Usage = D3D11_USAGE_STAGING,
                    BindFlags = 0,
                    CPUAccessFlags = D3D11_CPU_ACCESS_READ,
                    MiscFlags = 0,
                };
                if (Failed(Device_CreateTexture2D(_dev, in td, out _probeTex)) || _probeTex == null)
                    return false;
            }

            for (int i = 0; i < 8; i++)
            {
                D3D11_BOX box = new()
                {
                    Left = (uint)xs[i],
                    Top = (uint)ys[i],
                    Front = 0,
                    Right = (uint)(xs[i] + 1),
                    Bottom = (uint)(ys[i] + 1),
                    Back = 1,
                };
                Context_CopySubresourceRegion(_ctx, _probeTex, 0, (uint)i, 0, 0, s.TexBgra, 0, &box);
            }

            if (Failed(Context_Map(_ctx, _probeTex, 0, D3D11_MAP_READ, 0, out D3D11_MAPPED_SUBRESOURCE map)))
                return false;

            byte* p = (byte*)map.pData;
            for (int i = 0; i < 8; i++)
            {
                byte* px = p + i * 4;
                if (px[0] > 4 || px[1] > 4 || px[2] > 4)
                    qLit[i / 2] = true;
            }
            Context_Unmap(_ctx, _probeTex, 0);
        }
        else if (s.CpuMirror is not null)
        {
            for (int i = 0; i < 8; i++)
            {
                int off = ys[i] * s.CpuStride + xs[i] * 4;
                if (s.CpuMirror[off] > 4 || s.CpuMirror[off + 1] > 4 || s.CpuMirror[off + 2] > 4)
                    qLit[i / 2] = true;
            }
        }
        else
        {
            return false;
        }

        // Reject full-black frames AND L-shaped transitional frames (old small desktop in TL, black in TR/BL/BR).
        if (!qLit[0] && !qLit[1] && !qLit[2] && !qLit[3])
            return true;
        if (qLit[0] && (!qLit[1] || !qLit[2] || !qLit[3]))
            return true;

        return false;
    }

    private bool EnsureCpuMirrorLocked(GfxSurface s, HvRdpRect needRect, bool syncExisting)
    {
        if (s.CpuMirror is null)
        {
            s.CpuStride = s.Width * 4;
            s.CpuMirror = new byte[s.CpuStride * s.Height];
        }

        if (!_isHardwareD3D11 || !syncExisting || !s.GpuAheadValid)
            return true;

        HvRdpRect ov = needRect.Intersect(s.GpuAheadBox);
        if (!ov.IsEmpty)
        {
            if (!ReadbackRectToCpuLocked(s, ov))
                return false;
            if (ov.Contains(s.GpuAheadBox))
                s.GpuAheadValid = false;
        }

        return true;
    }

    private bool ReadbackRectToCpuLocked(GfxSurface s, HvRdpRect rect)
    {
        if (!_isHardwareD3D11)
            return s.CpuMirror is not null;
        if (s.CpuMirror is null || s.TexBgra == null)
            return false;

        if (!CheckedRect.TryClamp(rect.Left, rect.Top, rect.Right, rect.Bottom, s.Width, s.Height, out HvRdpRect r))
            return true;

        int rw = r.Width;
        int rh = r.Height;
        if (!EnsureStagingLocked(rw, rh))
            return false;

        D3D11_BOX box = new()
        {
            Left = (uint)r.Left,
            Top = (uint)r.Top,
            Front = 0,
            Right = (uint)r.Right,
            Bottom = (uint)r.Bottom,
            Back = 1,
        };
        Context_CopySubresourceRegion(_ctx, _stagingTex, 0, 0, 0, 0, s.TexBgra, 0, &box);

        if (Failed(Context_Map(_ctx, _stagingTex, 0, D3D11_MAP_READ, 0, out D3D11_MAPPED_SUBRESOURCE map)))
            return false;

        byte* sp = (byte*)map.pData;
        int rowBytes = rw * 4;
        fixed (byte* dstBase = s.CpuMirror)
        {
            for (int y = 0; y < rh; y++)
            {
                Buffer.MemoryCopy(
                    sp + (long)y * map.RowPitch,
                    dstBase + (long)(r.Top + y) * s.CpuStride + (long)r.Left * 4,
                    rowBytes,
                    rowBytes);
            }
        }

        Context_Unmap(_ctx, _stagingTex, 0);
        return true;
    }

    private void UploadCpuRectLocked(GfxSurface s, HvRdpRect rect)
    {
        if (s.CpuMirror is null)
            return;
        if (!CheckedRect.TryClamp(rect.Left, rect.Top, rect.Right, rect.Bottom, s.Width, s.Height, out HvRdpRect r))
            return;

        if (s.PixelFormat == GfxSurfacePixelFormat.Xrgb8888)
            ForceOpaqueAlpha(s.CpuMirror, s.CpuStride, r);

        if (!_isHardwareD3D11 || s.TexBgra == null)
            return;

        D3D11_BOX box = new()
        {
            Left = (uint)r.Left,
            Top = (uint)r.Top,
            Front = 0,
            Right = (uint)r.Right,
            Bottom = (uint)r.Bottom,
            Back = 1,
        };

        fixed (byte* basePtr = s.CpuMirror)
        {
            byte* src = basePtr + (long)r.Top * s.CpuStride + (long)r.Left * 4;
            Context_UpdateSubresource(_ctx, s.TexBgra, 0, &box, src, (uint)s.CpuStride, 0);
        }
    }

    private void UploadRegion16Locked(GfxSurface s, Region16 region)
    {
        ReadOnlySpan<HvRdpRect> rects = region.Rectangles;
        if (rects.IsEmpty)
            return;

        long sumArea = 0;
        HvRdpRect bbox = default;
        int valid = 0;

        for (int i = 0; i < rects.Length; i++)
        {
            if (!CheckedRect.TryClamp(rects[i].Left, rects[i].Top, rects[i].Right, rects[i].Bottom, s.Width, s.Height, out HvRdpRect r))
                continue;

            sumArea += (long)r.Width * r.Height;
            bbox = valid == 0 ? r : bbox.UnionBounds(r);
            valid++;
        }

        if (valid == 0)
            return;

        long bboxArea = (long)bbox.Width * bbox.Height;
        if (valid == 1 || sumArea == bboxArea)
        {
            UploadCpuRectLocked(s, bbox);
            s.RecordDirty(bbox);
            return;
        }

        bool havePending = false;
        HvRdpRect pending = default;
        for (int i = 0; i < rects.Length; i++)
        {
            if (!CheckedRect.TryClamp(rects[i].Left, rects[i].Top, rects[i].Right, rects[i].Bottom, s.Width, s.Height, out HvRdpRect rr))
                continue;

            if (havePending && rr.Left == pending.Left && rr.Right == pending.Right && rr.Top == pending.Bottom)
            {
                pending = new HvRdpRect(pending.Left, pending.Top, pending.Right, rr.Bottom);
            }
            else if (havePending && rr.Top == pending.Top && rr.Bottom == pending.Bottom && rr.Left == pending.Right)
            {
                pending = new HvRdpRect(pending.Left, pending.Top, rr.Right, pending.Bottom);
            }
            else
            {
                if (havePending)
                {
                    UploadCpuRectLocked(s, pending);
                    s.RecordDirty(pending);
                }
                pending = rr;
                havePending = true;
            }
        }

        if (havePending)
        {
            UploadCpuRectLocked(s, pending);
            s.RecordDirty(pending);
        }
    }

    private bool EnsureStagingLocked(int w, int h)
    {
        if (_stagingTex != null && _stagingW >= w && _stagingH >= h)
            return true;

        SafeRelease(ref _stagingTex);
        _stagingW = 0;
        _stagingH = 0;

        D3D11_TEXTURE2D_DESC td = new()
        {
            Width = (uint)w,
            Height = (uint)h,
            MipLevels = 1,
            ArraySize = 1,
            Format = DXGI_FORMAT_B8G8R8A8_UNORM,
            SampleDesc = new DXGI_SAMPLE_DESC { Count = 1, Quality = 0 },
            Usage = D3D11_USAGE_STAGING,
            BindFlags = 0,
            CPUAccessFlags = D3D11_CPU_ACCESS_READ,
            MiscFlags = 0,
        };

        if (Failed(Device_CreateTexture2D(_dev, in td, out _stagingTex)) || _stagingTex == null)
            return false;

        _stagingW = w;
        _stagingH = h;
        return true;
    }

    private bool EnsureSurfaceYuv444Locked(GfxSurface s)
    {
        if (s.TexY444 != null && s.TexU444 != null && s.TexV444 != null &&
            s.RtvY444 != null && s.RtvU444 != null && s.RtvV444 != null &&
            s.SrvY444 != null && s.SrvU444 != null && s.SrvV444 != null)
        {
            return true;
        }

        s.FreeYuv444();
        D3D11_TEXTURE2D_DESC td = new()
        {
            Width = (uint)s.Width,
            Height = (uint)s.Height,
            MipLevels = 1,
            ArraySize = 1,
            Format = DXGI_FORMAT_R8_UNORM,
            SampleDesc = new DXGI_SAMPLE_DESC { Count = 1, Quality = 0 },
            Usage = D3D11_USAGE_DEFAULT,
            BindFlags = D3D11_BIND_RENDER_TARGET | D3D11_BIND_SHADER_RESOURCE,
            CPUAccessFlags = 0,
            MiscFlags = 0,
        };

        if (Failed(Device_CreateTexture2D(_dev, in td, out s.TexY444)) ||
            Failed(Device_CreateTexture2D(_dev, in td, out s.TexU444)) ||
            Failed(Device_CreateTexture2D(_dev, in td, out s.TexV444)) ||
            Failed(Device_CreateRenderTargetView(_dev, s.TexY444, out s.RtvY444)) ||
            Failed(Device_CreateRenderTargetView(_dev, s.TexU444, out s.RtvU444)) ||
            Failed(Device_CreateRenderTargetView(_dev, s.TexV444, out s.RtvV444)) ||
            Failed(Device_CreateShaderResourceView(_dev, s.TexY444, null, out s.SrvY444)) ||
            Failed(Device_CreateShaderResourceView(_dev, s.TexU444, null, out s.SrvU444)) ||
            Failed(Device_CreateShaderResourceView(_dev, s.TexV444, null, out s.SrvV444)))
        {
            s.FreeYuv444();
            return false;
        }

        return true;
    }

    private void DrawShaderBegin(void* ps, uint numRtv, void** rtvs, uint numSrv, void** srvs, uint surfW, uint surfH)
    {
        Context_RSSetState(_ctx, _rsNone);
        D3D11_VIEWPORT vp = new()
        {
            TopLeftX = 0.0f,
            TopLeftY = 0.0f,
            Width = surfW,
            Height = surfH,
            MinDepth = 0.0f,
            MaxDepth = 1.0f,
        };
        Context_RSSetViewports(_ctx, in vp);
        Context_OMSetRenderTargets(_ctx, numRtv, rtvs, null);
        Context_VSSetShader(_ctx, _vsQuad);
        void* cb = _paramsCb;
        Context_VSSetConstantBuffers(_ctx, 0, 1, &cb);
        Context_PSSetShader(_ctx, ps);
        Context_PSSetConstantBuffers(_ctx, 0, 1, &cb);
        if (numSrv > 0)
            Context_PSSetShaderResources(_ctx, 0, numSrv, srvs);
        Context_IASetPrimitiveTopology(_ctx, D3D11_PRIMITIVE_TOPOLOGY_TRIANGLESTRIP);
    }

    internal static GfxParamsCB SamplingParameters(uint width, uint height, uint extraZ, uint pass,
        uint auxiliaryHeight = 0) => new()
    {
        DstRight = width, DstBottom = auxiliaryHeight == 0 ? height : auxiliaryHeight,
        SurfW = width, SurfH = height, ExtraZ = extraZ, ExtraW = pass
    };

    private void BindSampling(uint width, uint height, uint extraZ, uint pass, uint auxiliaryHeight = 0)
    {
        var sampling = SamplingParameters(width, height, extraZ, pass, auxiliaryHeight);
        void* buffer = _samplingCb;
        Context_UpdateSubresource(_ctx, buffer, 0, null, &sampling, 0, 0);
        Context_PSSetConstantBuffers(_ctx, 0, 1, &buffer);
    }

    private void DrawShaderQuad(HvRdpRect rect, uint surfW, uint surfH, uint extraZ, uint extraW)
    {
        if (rect.IsEmpty)
            return;

        GfxParamsCB cb = new()
        {
            DstLeft = (uint)rect.Left,
            DstTop = (uint)rect.Top,
            DstRight = (uint)rect.Right,
            DstBottom = (uint)rect.Bottom,
            SurfW = surfW,
            SurfH = surfH,
            ExtraZ = extraZ,
            ExtraW = extraW,
        };
        Context_UpdateSubresource(_ctx, _paramsCb, 0, null, &cb, 0, 0);
        Context_Draw(_ctx, 4, 0);
    }

    private void DrawShaderEnd()
    {
        void** nullViews = stackalloc void*[4] { null, null, null, null };
        Context_PSSetShaderResources(_ctx, 0, 4, nullViews);
        Context_OMSetRenderTargets(_ctx, 4, nullViews, null);
    }

    private void DrawShaderRect(void* ps, uint numRtv, void** rtvs, uint numSrv, void** srvs, HvRdpRect rect, uint surfW, uint surfH, uint extraZ, uint extraW)
    {
        if (rect.IsEmpty)
            return;
        DrawShaderBegin(ps, numRtv, rtvs, numSrv, srvs, surfW, surfH);
        DrawShaderQuad(rect, surfW, surfH, extraZ, extraW);
        DrawShaderEnd();
    }

    private void DrawChromaV1Rect(uint numRtv, void** rtvs, void** srvs, HvRdpRect rect, uint surfW, uint surfH, uint alignedWidth, uint pass, uint auxiliaryHeight)
    {
        if (rect.IsEmpty)
            return;
        DrawShaderBegin(_psAvc444ChromaV1, numRtv, rtvs, 2, srvs, surfW, surfH);
        // 顶点着色器只绘制本次更新区域。像素着色器以整张表面为原点读取
        // 16 行一组的色度数据，局部矩形不能改变组内的行号。
        BindSampling(surfW, surfH, alignedWidth, pass, auxiliaryHeight);
        DrawShaderQuad(rect, surfW, surfH, alignedWidth, pass);
        DrawShaderEnd();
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

    internal uint DeviceRefsAfterRelease { get; private set; }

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

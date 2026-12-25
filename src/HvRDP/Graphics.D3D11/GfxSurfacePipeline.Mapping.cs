using System.Runtime.InteropServices;
using static HvRDP.Graphics.D3D11.D3D11ComInterop;

namespace HvRDP.Graphics.D3D11;

internal sealed unsafe partial class GfxSurfacePipeline
{
    private void* _psScaleBgra;
    private GfxSurface? _mappedCanvas;

    public void MapSurfaceToOutput(ushort id, int x, int y, ulong nowMs) =>
        MapSurface(id, null, x, y, 0, 0, 0, 0, nowMs);

    public void MapSurfaceToScaledOutput(ushort id, int x, int y, int width, int height, ulong nowMs) =>
        MapSurface(id, null, x, y, 0, 0, width, height, nowMs);

    public void MapSurfaceToScaledWindow(ushort id, ulong windowId, int sourceW, int sourceH,
        int targetW, int targetH, ulong nowMs) =>
        MapSurface(id, windowId, 0, 0, sourceW, sourceH, targetW, targetH, nowMs);

    private void MapSurface(ushort id, ulong? window, int x, int y, int sourceW, int sourceH,
        int targetW, int targetH, ulong nowMs)
    {
        Action[]? callbacks = null;
        bool wakeCpu = false;
        (int W, int H)? dims = null;
        lock (_lock)
        {
            if (_disposed || FindSurfaceLocked(id) is not { } s)
                return;

            if (window is null)
                (sourceW, sourceH) = (s.Width, s.Height);
            if (targetW == 0 && targetH == 0)
                (targetW, targetH) = (sourceW, sourceH);

            if (sourceW > s.Width || sourceH > s.Height || !IsValidSurfaceSize(sourceW, sourceH) ||
                !IsValidSurfaceSize(targetW, targetH) || x < 0 || y < 0)
                throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Invalid graphics surface mapping.");

            // A reset may precede desktop mapping by seconds during sign-in.
            // Only the first binding starts the visible transition. Rebinding
            // while a dark frame is deferred must not extend its deadline.
            if (_awaitingFullResizeFrame && !_hasMappedSurface && !_resizeDeferredPending)
                _resizeGateStartMs = nowMs;

            // Each window has one binding. Desktop surfaces may occupy adjacent rectangles.
            for (int i = _mappings.Count - 1; i >= 0; i--)
            {
                var old = _mappings[i];
                if (old == s || (old.WindowId == window &&
                    (window.HasValue || (old.OriginX == x && old.OriginY == y))))
                    UnmapLocked(old);
            }

            s.OriginX = x;
            s.OriginY = y;
            s.WindowId = window;
            s.SourceWidth = sourceW;
            s.SourceHeight = sourceH;
            s.TargetWidth = targetW;
            s.TargetHeight = targetH;
            s.FrameDirtyFull = true;
            _mappings.Add(s);
            if (s.HasContent && !_inFrame)
                PublishOutputLocked(nowMs, out callbacks, out wakeCpu, out dims);
        }

        if (dims.HasValue)
            _onGpuOutputDimensionsReady?.Invoke(dims.Value.W, dims.Value.H);
        if (wakeCpu)
            _signalDispatcher();
        if (callbacks is not null)
            InvokeCallbacksSafely(callbacks);
    }

    private void UnmapLocked(GfxSurface s)
    {
        if (!_mappings.Remove(s))
            return;
        foreach (var other in _mappings)
            other.FrameDirtyFull = true;
    }

    private GfxSurface? GetActiveMappingLocked()
    {
        // Console consumers own a single output. Keep independent RemoteApp bindings
        // and select the last updated window only when there is no desktop output.
        GfxSurface? window = null;
        for (int i = _mappings.Count - 1; i >= 0; i--)
        {
            var s = _mappings[i];
            if (!s.HasContent)
                continue;
            if (!s.WindowId.HasValue)
                return s;
            if (window is null || (s.FrameDirtyFull || s.FrameDirtyCount != 0) &&
                !window.FrameDirtyFull && window.FrameDirtyCount == 0)
                window = s;
        }
        return window;
    }

    private (int Width, int Height) GetMappingSizeLocked(GfxSurface s) =>
        s.WindowId.HasValue || _outputWidth == 0 ? (s.TargetWidth, s.TargetHeight) : (_outputWidth, _outputHeight);

    private bool IsDirectMappingLocked(GfxSurface s, int w, int h) =>
        (_mappings.Count == 1 || s.WindowId.HasValue) && s.OriginX == 0 && s.OriginY == 0 &&
        s.Width == w && s.Height == h && s.SourceWidth == w && s.SourceHeight == h &&
        s.TargetWidth == w && s.TargetHeight == h;

    private bool HasMappedChangesLocked(GfxSurface active)
    {
        foreach (var s in _mappings)
            if (s.WindowId == active.WindowId && s.HasContent && (s.FrameDirtyFull || s.FrameDirtyCount != 0))
                return true;
        return false;
    }

    private void ClearMappedDirtyLocked(GfxSurface active)
    {
        foreach (var s in _mappings)
        {
            if (s.WindowId != active.WindowId)
                continue;
            s.FrameDirtyCount = 0;
            s.FrameDirtyFull = false;
        }
    }

    private bool ReadSourceLocked(GfxSurface s)
    {
        var full = new HvRdpRect(0, 0, s.Width, s.Height);
        if (!EnsureCpuMirrorLocked(s, full, syncExisting: false) || !ReadbackRectToCpuLocked(s, full))
            return false;
        s.GpuAheadValid = false;
        return s.CpuMirror is not null;
    }

    private bool SubmitMappedFrameLocked(GfxSurface active)
    {
        var (w, h) = GetMappingSizeLocked(active);
        if (!IsValidSurfaceSize(w, h))
            return false;
        if (IsDirectMappingLocked(active, w, h))
            return ReadSourceLocked(active) &&
                _compositor.SubmitFrame(active.CpuMirror.AsSpan(0, active.CpuStride * h), w, h, active.CpuStride, bottomUp: false);

        // Never scale in place. Later progressive updates and cache copies need native pixels.
        var canvas = GetCanvasLocked(w, h);
        canvas.CpuStride = w * 4;
        canvas.CpuMirror ??= new byte[w * h * 4];
        var pixels = MemoryMarshal.Cast<byte, uint>(canvas.CpuMirror.AsSpan());
        pixels.Fill(0xFF000000);
        foreach (var s in _mappings)
        {
            if (!s.HasContent || s.WindowId != active.WindowId || s.OriginX >= w || s.OriginY >= h)
                continue;
            if (!ReadSourceLocked(s))
                return false;
            var src = MemoryMarshal.Cast<byte, uint>(s.CpuMirror.AsSpan());
            int cols = Math.Min(s.TargetWidth, w - s.OriginX);
            int rows = Math.Min(s.TargetHeight, h - s.OriginY);
            for (int y = 0; y < rows; y++)
            {
                int sy = (2 * y + 1) * s.SourceHeight / (2 * s.TargetHeight);
                var row = src.Slice(sy * (s.CpuStride / 4), s.SourceWidth);
                var dst = pixels.Slice((s.OriginY + y) * w + s.OriginX, cols);
                if (s.SourceWidth == s.TargetWidth)
                    row[..cols].CopyTo(dst);
                else
                    for (int x = 0; x < cols; x++)
                        dst[x] = row[(2 * x + 1) * s.SourceWidth / (2 * s.TargetWidth)];
            }
        }
        return _compositor.SubmitFrame(canvas.CpuMirror, w, h, canvas.CpuStride, bottomUp: false);
    }

    private GfxSurface GetCanvasLocked(int w, int h)
    {
        if (_mappedCanvas is null || _mappedCanvas.Width != w || _mappedCanvas.Height != h)
        {
            _mappedCanvas?.Dispose();
            _mappedCanvas = new GfxSurface { Width = w, Height = h };
        }
        return _mappedCanvas;
    }

    private void* GetMappedTextureLocked(GfxSurface active, int w, int h)
    {
        if (IsDirectMappingLocked(active, w, h))
            return active.TexBgra;

        var canvas = GetCanvasLocked(w, h);
        if (canvas.TexBgra == null)
        {
            D3D11_TEXTURE2D_DESC desc = new()
            {
                Width = (uint)w, Height = (uint)h, MipLevels = 1, ArraySize = 1,
                Format = DXGI_FORMAT_B8G8R8A8_UNORM,
                SampleDesc = new DXGI_SAMPLE_DESC { Count = 1 },
                Usage = D3D11_USAGE_DEFAULT, BindFlags = D3D11_BIND_RENDER_TARGET,
            };
            if (Failed(Device_CreateTexture2D(_dev, in desc, out canvas.TexBgra)) ||
                Failed(Device_CreateRenderTargetView(_dev, canvas.TexBgra, out canvas.RtvBgra)))
            {
                canvas.Dispose();
                _mappedCanvas = null;
                return null;
            }
        }

        void* rtv = canvas.RtvBgra;
        Context_ClearRenderTargetView(_ctx, rtv, 0, 0, 0, 1);
        foreach (var s in _mappings)
        {
            if (!s.HasContent || s.WindowId != active.WindowId || s.OriginX >= w || s.OriginY >= h)
                continue;
            if (s.SrvBgra == null && Failed(Device_CreateShaderResourceView(_dev, s.TexBgra, null, out s.SrvBgra)))
                return null;
            void* srv = s.SrvBgra;
            var target = new HvRdpRect(s.OriginX, s.OriginY, s.OriginX + s.TargetWidth, s.OriginY + s.TargetHeight);
            DrawShaderRect(_psScaleBgra, 1, &rtv, 1, &srv, target, (uint)w, (uint)h, (uint)s.SourceWidth, (uint)s.SourceHeight);
        }
        return canvas.TexBgra;
    }
}

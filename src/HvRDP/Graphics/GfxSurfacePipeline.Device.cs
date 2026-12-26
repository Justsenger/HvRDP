using HvRDP.Codecs;
using HvRDP.Memory;
using static HvRDP.Graphics.D3D11ComInterop;

namespace HvRDP.Graphics;

internal sealed unsafe partial class GfxSurfacePipeline : IDisposable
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

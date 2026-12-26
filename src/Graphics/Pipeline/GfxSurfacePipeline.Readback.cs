using HvRDP.Codecs;
using static HvRDP.Graphics.D3D11ComInterop;

namespace HvRDP.Graphics;

internal sealed unsafe partial class GfxSurfacePipeline
{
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
}

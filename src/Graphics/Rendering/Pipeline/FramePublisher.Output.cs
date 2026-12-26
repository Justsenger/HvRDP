using System.Runtime.InteropServices;
using HvRDP.Codecs;

namespace HvRDP.Graphics;

internal sealed unsafe partial class FramePublisher
{
    /// <summary>
    /// Performs an on-demand GPU→CPU readback for a frame capture when GPU zero-copy is active,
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
            if (!_store.HasMappedSurface || _syncedCpuSeq == seq)
                goto exit;

            GfxSurface? s = _store.GetActiveMappingLocked();
            if (s is not { HasContent: true })
                goto exit;

            captured = SubmitMappedFrameLocked(s);
            if (captured)
                _syncedCpuSeq = seq;
        }

    exit:
        Notify(gpuCallbacks, wakeCpu, gpuDims);

        if (captured)
        {
            _ = _compositor.PromotePendingToFront();
            return true;
        }
        return false;
    }

    internal void PublishOutputLocked(
        ulong nowMs,
        out Action[]? gpuCallbacks,
        out bool wakeCpu,
        out (int W, int H)? gpuDimsReady)
    {
        gpuCallbacks = null;
        wakeCpu = false;
        gpuDimsReady = null;

        if (!_store.HasMappedSurface)
            return;

        GfxSurface? s = _store.GetActiveMappingLocked();
        if (s is not { HasContent: true })
            return;

        var (outW, outH) = _store.GetMappingSizeLocked(s);
        if (!SurfaceStore.IsValidSurfaceSize(outW, outH))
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
            bool ready = covered && !_backend.SurfaceLooksTransitionalBlackLocked(s);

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

        if (_backend.IsHardwareD3D11)
        {
            _pool.GetDeliveryMode(outW, outH, out bool useGpu, out bool needsResize);
            if (useGpu)
            {
                void* texture = (!needsResize || _pool.Resize(_backend.Device, outW, outH))
                    ? _store.GetMappedTextureLocked(s, outW, outH) : null;
                if (texture != null && _pool.TryPublish(_backend.Context, texture, outW, outH, 0, 0, outW, outH, nowMs, out gpuCallbacks))
                {
                    _store.ClearMappedDirtyLocked(s);
                    gpuDimsReady = (outW, outH);
                    return;
                }
                // A CPU publication supersedes any unconsumed handle.
                _pool.DiscardPendingFrame();
                s.FrameDirtyFull = true;
            }
        }

        // Keep the dirty-rectangle fast path for a direct desktop mapping.
        if (!_store.HasMappedChangesLocked(s))
            return;

        if (s.FrameDirtyFull || !_store.IsDirectMappingLocked(s, outW, outH))
        {
            if (SubmitMappedFrameLocked(s))
            {
                _store.ClearMappedDirtyLocked(s);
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

        if (_backend.EnsureCpuMirrorLocked(s, bounds, syncExisting: false) && s.CpuMirror is not null)
        {
            // Read the union once when it also covers all GPU-only pixels, including gaps.
            bool cover = s.GpuAheadValid && bounds.Contains(s.GpuAheadBox);
            bool readbackOk = true;
            if (cover) readbackOk = _backend.ReadbackRectToCpuLocked(s, bounds);
            else for (int i = 0; i < rcCount && readbackOk; i++)
                readbackOk = _backend.ReadbackRectToCpuLocked(s, rects[i]);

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

    private bool ReadSourceLocked(GfxSurface s)
    {
        var full = new HvRdpRect(0, 0, s.Width, s.Height);
        if (!_backend.EnsureCpuMirrorLocked(s, full, syncExisting: false) || !_backend.ReadbackRectToCpuLocked(s, full))
            return false;
        s.GpuAheadValid = false;
        return s.CpuMirror is not null;
    }

    private bool SubmitMappedFrameLocked(GfxSurface active)
    {
        var (w, h) = _store.GetMappingSizeLocked(active);
        if (!SurfaceStore.IsValidSurfaceSize(w, h))
            return false;
        if (_store.IsDirectMappingLocked(active, w, h))
            return ReadSourceLocked(active) &&
                _compositor.SubmitFrame(active.CpuMirror.AsSpan(0, active.CpuStride * h), w, h, active.CpuStride, bottomUp: false);

        // Never scale in place. Later progressive updates and cache copies need native pixels.
        var canvas = _store.GetCanvasLocked(w, h);
        canvas.CpuStride = w * 4;
        canvas.CpuMirror ??= new byte[w * h * 4];
        var pixels = MemoryMarshal.Cast<byte, uint>(canvas.CpuMirror.AsSpan());
        pixels.Fill(0xFF000000);
        foreach (var s in _store.Mappings)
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
}

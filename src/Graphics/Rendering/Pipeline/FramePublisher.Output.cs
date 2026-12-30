using System.Runtime.InteropServices;
using HvRDP.Codecs;

namespace HvRDP.Graphics;

internal sealed unsafe partial class FramePublisher
{
    private ulong? _gpuRetryAt;
    private int _gpuRetryDelay;
    private bool _gpuRetryHasNewContent;

    // A subscription opened during recovery must survive the CPU connection.
    // The normal path still handles immediate presentation outside the lock.
    internal IDisposable SubscribeAcrossRecovery(Action callback, out IHvRdpGpuFrameReader reader)
    {
        var subscription = SubscribeGpuFrames(callback, out reader);
        if (subscription is not UnsupportedGpuSubscription) return subscription;
        lock (_lock)
        {
            if (_disposed || _backend.DeviceLossCount == 0) return subscription;
            var deferred = new GpuFrameSubscription(this, callback);
            _pool.OpenSubscriber(callback);
            reader = deferred;
            // Activation may have won the race with the initial hardware check.
            if (_backend.IsHardwareD3D11 && _store.HasMappedSurface)
                _gpuRetryAt = (ulong)Environment.TickCount64;
            return deferred;
        }
    }

    internal void CancelGpuRetry()
    {
        _gpuRetryAt = null;
        _gpuRetryDelay = 0;
        _gpuRetryHasNewContent = false;
    }

    private bool TryGpuLocked(GfxSurface s, int w, int h, ulong now, bool resize, out Action[]? callbacks, bool isRefinement = false)
    {
        callbacks = null;
        void* texture = (!resize || _pool.Resize(_backend.Device, w, h))
            ? _store.GetMappedTextureLocked(s, w, h) : null;
        if (texture != null && _pool.TryPublish(_backend.Context, texture, w, h, 0, 0, w, h, now, out callbacks, isRefinement))
        {
            CancelGpuRetry();
            _store.ClearMappedDirtyLocked(s);
            return true;
        }

        if (!isRefinement)
            _gpuRetryHasNewContent = true;

        // Retry even on a static desktop. Allow the pool to retire blocked slots.
        if (_gpuRetryAt is null || now >= _gpuRetryAt)
        {
            _gpuRetryDelay = _gpuRetryDelay == 0 ? 100 : Math.Min(1000, _gpuRetryDelay * 2);
            _gpuRetryAt = now + (ulong)_gpuRetryDelay;
        }
        return false;
    }

    internal int RetryGpuOutputLocked(ulong now, int wait, out Action[]? callbacks, out (int W, int H)? dims)
    {
        callbacks = null;
        dims = null;
        if (_gpuRetryAt is not ulong due) return wait;
        if (_disposed || !_backend.IsHardwareD3D11 || _awaitingFullResizeFrame ||
            _store.GetActiveMappingLocked() is not { HasContent: true } s)
        {
            CancelGpuRetry();
            return wait;
        }
        if (now < due) return (int)Math.Min((ulong)wait, due - now);

        var (w, h) = _store.GetMappingSizeLocked(s);
        _pool.GetDeliveryMode(w, h, out bool useGpu, out bool resize);
        if (!useGpu || !SurfaceStore.IsValidSurfaceSize(w, h))
        {
            CancelGpuRetry();
            return wait;
        }
        bool cpuCurrent = !_store.HasMappedChangesLocked(s) && _syncedCpuSeq == _pool.CurrentSequence;
        bool retryRefinement = !_gpuRetryHasNewContent;
        if (!TryGpuLocked(s, w, h, now, resize, out callbacks, retryRefinement))
            return Math.Min(wait, _gpuRetryDelay);

        if (cpuCurrent) _syncedCpuSeq = _pool.CurrentSequence;
        dims = (w, h);
        return wait;
    }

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
            if (_disposed || (FrameOpen && _directReaders.Count != 0))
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

            GfxSurface? s = PublishedMappingLocked();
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
        out (int W, int H)? gpuDimsReady,
        bool isRefinement = false, bool forcePublish = false)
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

        bool changed = _store.HasMappedChangesLocked(s);
        if (!changed && !forcePublish && !_directReplay && _gpuRetryAt is null && _pool.CurrentSequence != 0)
        {
            if (_directRenotify && !FrameOpen)
            {
                _directRenotify = false;
                gpuCallbacks = DirectCallbacks;
            }
            return;
        }

        if (_backend.IsHardwareD3D11)
        {
            _backend.FlushUploadsLocked();
            bool enabled = _pool.GetDeliveryMode(outW, outH, out bool shared, out bool needsResize);
            bool direct = enabled && _directReaders.Count != 0;
            if (direct && FrameOpen)
            {
                _directReplay = true;
                return;
            }
            _directReplay = _directRenotify = false;
            if (!shared) CancelGpuRetry();
            bool published = shared && TryGpuLocked(s, outW, outH, nowMs, needsResize, out gpuCallbacks, isRefinement);
            if (direct)
            {
                // Direct-only publication never acquires a shared slot or a keyed mutex.
                // Advance the common sequence so a screenshot sees each new publication.
                long sequence = published ? _pool.CurrentSequence :
                    _pool.AdvanceSequenceOnly(_directWidth != outW || _directHeight != outH);
                if (!published)
                {
                    if (shared) _pool.DiscardPendingFrame(); // The shared retry will do a full copy.
                    _store.ClearMappedDirtyLocked(s);
                }
                RecordDirectLocked(s, outW, outH, sequence, isRefinement);
                gpuCallbacks = gpuCallbacks == null ? DirectCallbacks : [.. gpuCallbacks, .. DirectCallbacks];
            }
            if (direct || published)
            {
                gpuDimsReady = (outW, outH);
                return;
            }
            if (shared) s.FrameDirtyFull = true;
        }

        // Keep the dirty-rectangle fast path for a direct desktop mapping.
        if (!changed && !s.FrameDirtyFull)
            return;

        if (s.FrameDirtyFull || !_store.IsDirectMappingLocked(s, outW, outH))
        {
            if (SubmitMappedFrameLocked(s, isRefinement))
            {
                _pool.DiscardPendingFrame();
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

        bool mirrorCurrent = !s.GpuAheadValid && s.CpuMirror is not null;
        if (_backend.EnsureCpuMirrorLocked(s, bounds, syncExisting: false) && s.CpuMirror is not null)
        {
            // Read the union once when it also covers all GPU-only pixels, including gaps.
            bool cover = s.GpuAheadValid && bounds.Contains(s.GpuAheadBox);
            bool readbackOk = true;
            if (cover) readbackOk = _backend.ReadbackRectToCpuLocked(s, bounds);
            else if (!mirrorCurrent)
                for (int i = 0; i < rcCount && readbackOk; i++)
                    readbackOk = _backend.ReadbackRectToCpuLocked(s, rects[i]);

            if (readbackOk && _compositor.SubmitFrameRegions(s.CpuMirror.AsSpan(0, s.CpuStride * s.Height),
                s.Width, s.Height, s.CpuStride, bottomUp: false, rects, forceFull: false, isRefinement))
            {
                if (cover) s.GpuAheadValid = false;
                _store.ClearMappedDirtyLocked(s);
                _syncedCpuSeq = _pool.AdvanceSequenceOnly();
                wakeCpu = true;
            }
        }
    }

    private bool ReadSourceLocked(GfxSurface s)
    {
        _backend.FlushUploadsLocked();
        var full = new HvRdpRect(0, 0, s.Width, s.Height);
        bool current = !s.GpuAheadValid && s.CpuMirror is not null;
        if (!_backend.EnsureCpuMirrorLocked(s, full, syncExisting: false) ||
            (!current && !_backend.ReadbackRectToCpuLocked(s, full)))
            return false;
        s.GpuAheadValid = false;
        return s.CpuMirror is not null;
    }

    private bool SubmitMappedFrameLocked(GfxSurface active, bool isRefinement = false)
    {
        var (w, h) = _store.GetMappingSizeLocked(active);
        if (!SurfaceStore.IsValidSurfaceSize(w, h))
            return false;
        if (_store.IsDirectMappingLocked(active, w, h))
            return ReadSourceLocked(active) &&
                _compositor.SubmitFrame(active.CpuMirror.AsSpan(0, active.CpuStride * h), w, h, active.CpuStride, bottomUp: false, isRefinement);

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
        return _compositor.SubmitFrame(canvas.CpuMirror, w, h, canvas.CpuStride, bottomUp: false, isRefinement);
    }
}

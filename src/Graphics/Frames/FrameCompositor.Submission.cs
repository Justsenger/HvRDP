using HvRDP.Codecs;

namespace HvRDP.Memory;

internal sealed unsafe partial class FrameCompositor
{
    /// <summary>
    /// Reserves the pending buffer before acquiring an external shared-memory mutex (e.g. VMMS FBR mutex).
    /// Must be paired with <see cref="CommitReservation"/> or <see cref="CancelReservation"/>.
    /// </summary>
    public bool TryBeginReservation(int width, int height, out bool needsFullFrame)
    {
        needsFullFrame = true;
        if (!CheckedRect.TryValidateSurface(width, height, HvRdpLimits.MaxFrameBufferBytes, out _, out int totalBytes))
            return false;

        Monitor.Enter(_captureGate);
        if (_disposed || _pending is null || !_pending.EnsureCapacity(totalBytes))
        {
            Monitor.Exit(_captureGate);
            return false;
        }

        bool sameAsBase = _hasBase && _baseWidth == width && _baseHeight == height;
        bool sameAsPending = _pendingReady && _pendingWidth == width && _pendingHeight == height;
        needsFullFrame = _pendingReady ? !(sameAsPending && (_pendingFull || sameAsBase)) : !sameAsBase;
        return true;
    }

    public bool WriteReservedRegions(
        byte* sourcePixels,
        int width,
        int height,
        int sourceStride,
        bool bottomUp,
        ReadOnlySpan<HvRdpRect> dirtyRects,
        bool forceFull,
        bool isRefinement = false)
    {
        if (_pending is null || sourcePixels == null || sourceStride < width * 4)
            return false;

        bool sameAsBase = _hasBase && _baseWidth == width && _baseHeight == height;
        bool sameAsPending = _pendingReady && _pendingWidth == width && _pendingHeight == height;
        bool needsFull = _pendingReady ? !(sameAsPending && (_pendingFull || sameAsBase)) : !sameAsBase;
        bool isFull = forceFull || needsFull;

        if (isFull || (dirtyRects.Length == 1 && dirtyRects[0] == new HvRdpRect(0, 0, width, height)))
        {
            var fullRect = new HvRdpRect(0, 0, width, height);
            _pending.UnderlayWidth = 0;
            _pending.UnderlayHeight = 0;
            _pending.ValidPixelSeq = 0;
            _pending.ValidWidth = 0;
            _pending.ValidHeight = 0;
            CopyRectFromSource(_pending.Pixels, width * 4, height, sourcePixels, sourceStride, bottomUp, fullRect);

            _pendingFull = true;
            _pendingWidth = width;
            _pendingHeight = height;
            _pendingBounds = fullRect;
            _pendingRects.Clear();
            _pendingReady = true;
            if (!isRefinement) _pendingHasNewContent = true;
            return true;
        }

        if (dirtyRects.IsEmpty)
            return true;

        HvRdpRect unionBounds = default;
        int copiedCount = 0;
        if (!_pendingReady || _pendingWidth != width || _pendingHeight != height)
        {
            _pendingFull = false;
            _pendingWidth = width;
            _pendingHeight = height;
            _pendingRects.Clear();
            _pendingBounds = default;
        }

        for (int i = 0; i < dirtyRects.Length; i++)
        {
            var r = dirtyRects[i];
            if (!CheckedRect.TryClamp(r.Left, r.Top, r.Right, r.Bottom, width, height, out var clamped))
                continue;

            CopyRectFromSource(_pending.Pixels, width * 4, height, sourcePixels, sourceStride, bottomUp, clamped);
            if (!_pendingFull)
                AppendCoalescedRect(_pendingRects, clamped);
            unionBounds = copiedCount == 0 ? clamped : unionBounds.UnionBounds(clamped);
            copiedCount++;
        }

        if (copiedCount == 0)
            return true;

        _pendingBounds = _pendingReady ? _pendingBounds.UnionBounds(unionBounds) : unionBounds;
        _pendingReady = true;
        if (!isRefinement) _pendingHasNewContent = true;
        return true;
    }

    public void CommitReservation()
    {
        Monitor.Exit(_captureGate);
    }

    public void CancelReservation()
    {
        Monitor.Exit(_captureGate);
    }

    public bool SubmitFrame(ReadOnlySpan<byte> pixels, int width, int height, int sourceStride, bool bottomUp, bool isRefinement = false)
    {
        var full = new HvRdpRect(0, 0, width, height);
        return SubmitFrameRegions(pixels, width, height, sourceStride, bottomUp, new ReadOnlySpan<HvRdpRect>(in full), forceFull: true, isRefinement);
    }

    public bool SubmitFrameRegions(
        ReadOnlySpan<byte> pixels,
        int width,
        int height,
        int sourceStride,
        bool bottomUp,
        ReadOnlySpan<HvRdpRect> dirtyRects,
        bool forceFull,
        bool isRefinement = false)
    {
        if (!CheckedRect.TryValidateSurface(width, height, HvRdpLimits.MaxFrameBufferBytes, out int minStride, out _))
            return false;
        if (sourceStride < minStride || (long)sourceStride * (height - 1) + minStride > pixels.Length)
            return false;

        if (!TryBeginReservation(width, height, out _))
            return false;

        try
        {
            fixed (byte* srcPtr = pixels)
            {
                return WriteReservedRegions(srcPtr, width, height, sourceStride, bottomUp, dirtyRects, forceFull, isRefinement);
            }
        }
        finally
        {
            CommitReservation();
        }
    }

    /// <summary>
    /// Writes a BGRA32 sub-rectangle (<paramref name="subRectPixels"/> starting at row 0, col 0 of the sub-rectangle)
    /// into <paramref name="destRect"/> of a <paramref name="desktopWidth"/>x<paramref name="desktopHeight"/> desktop.
    /// If the compositor does not yet have a base frame at this desktop resolution, clears the pending buffer to opaque black first.
    /// </summary>
    public bool SubmitSubRectBgra32(
        int desktopWidth,
        int desktopHeight,
        HvRdpRect destRect,
        ReadOnlySpan<byte> subRectPixels,
        int subRectStride,
        int subRectSourceHeight,
        bool bottomUp)
    {
        if (!CheckedRect.TryValidateSurface(desktopWidth, desktopHeight, HvRdpLimits.MaxFrameBufferBytes, out int deskStride, out int deskBytes))
            return false;
        if (!CheckedRect.TryClamp(destRect.Left, destRect.Top, destRect.Right, destRect.Bottom, desktopWidth, desktopHeight, out HvRdpRect clamped))
            return false;

        int copyW = clamped.Width;
        int copyH = clamped.Height;
        int offsetX = clamped.Left - destRect.Left;
        int offsetY = clamped.Top - destRect.Top;

        if (subRectStride < (offsetX + copyW) * 4 || subRectSourceHeight < offsetY + copyH)
            return false;
        if ((long)subRectStride * (subRectSourceHeight - 1) + (offsetX + copyW) * 4 > subRectPixels.Length)
            return false;

        if (!TryBeginReservation(desktopWidth, desktopHeight, out bool needsFull))
            return false;

        try
        {
            if (_pending is null)
                return false;

            if (needsFull)
            {
                var fullRect = new HvRdpRect(0, 0, desktopWidth, desktopHeight);
                _pending.UnderlayWidth = 0;
                _pending.UnderlayHeight = 0;
                _pending.ValidPixelSeq = 0;
                _pending.ValidWidth = 0;
                _pending.ValidHeight = 0;
                new Span<byte>(_pending.Pixels, deskBytes).Clear();
                FillOpaqueAlphaRect(_pending.Pixels, deskStride, fullRect);
                _pendingFull = true;
                _pendingWidth = desktopWidth;
                _pendingHeight = desktopHeight;
                _pendingBounds = fullRect;
                _pendingRects.Clear();
                _pendingReady = true;
            }
            else if (!_pendingReady || _pendingWidth != desktopWidth || _pendingHeight != desktopHeight)
            {
                _pendingFull = false;
                _pendingWidth = desktopWidth;
                _pendingHeight = desktopHeight;
                _pendingRects.Clear();
                _pendingBounds = default;
            }

            fixed (byte* srcBase = subRectPixels)
            {
                int rowBytes = copyW * 4;
                for (int r = 0; r < copyH; r++)
                {
                    int srcY = bottomUp ? (subRectSourceHeight - 1 - (offsetY + r)) : (offsetY + r);
                    byte* srcRow = srcBase + (long)srcY * subRectStride + (long)offsetX * 4;
                    byte* dstRow = _pending.Pixels + (long)(clamped.Top + r) * deskStride + (long)clamped.Left * 4;
                    Buffer.MemoryCopy(srcRow, dstRow, rowBytes, rowBytes);
                }
            }

            FillOpaqueAlphaRect(_pending.Pixels, deskStride, clamped);

            if (!_pendingFull)
            {
                AppendCoalescedRect(_pendingRects, clamped);
                _pendingBounds = _pendingReady ? _pendingBounds.UnionBounds(clamped) : clamped;
            }

            _pendingReady = true;
            return true;
        }
        finally
        {
            CommitReservation();
        }
    }
}

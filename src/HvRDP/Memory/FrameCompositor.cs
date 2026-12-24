using System.Runtime.Intrinsics;
using HvRDP.Codecs;

namespace HvRDP.Memory;

internal sealed unsafe class FrameCompositor : IDisposable
{
    private const int DirtyHistoryMax = 128;

    private readonly record struct DirtyHistoryEntry(ulong PixelSeq, HvRdpRect Rect);
    private sealed record CursorImage(int Width, int Height, int HotX, int HotY, byte[] Pixels);

    private readonly object _captureGate = new();
    private readonly object _frontGate = new();
    private readonly object _cursorGate = new();
    private readonly FrameLeasePool _pool = new();

    private FrameBufferSlot? _pending;
    private FrameBufferSlot? _front;
    private HvRdpFrame? _frontFrame;
    private long _lastDispatchedSequence = -1;

    private bool _pendingReady;
    private bool _pendingFull;
    private bool _hasBase;
    private int _pendingWidth;
    private int _pendingHeight;
    private int _baseWidth;
    private int _baseHeight;
    private HvRdpRect _pendingBounds;
    private readonly List<HvRdpRect> _pendingRects = new(32);

    private readonly DirtyHistoryEntry[] _history = new DirtyHistoryEntry[DirtyHistoryMax];
    private int _historyHead;
    private int _historyCount;
    private ulong _pixelSeq;
    private ulong _historyMinValidSeq;
    private long _sequence;

    private CursorImage? _cursor;
    private bool _cursorShapeInitialized;
    private bool _cursorEmitPending;
    private int _cursorX;
    private int _cursorY;
    private ulong _cursorRevision;
    private ulong _renderedCursorRevision;
    private int _nativeCursorMode;
    private bool _disposed;
    private bool _surfaceFrameOpen;

    internal void SetSurfaceFrameOpen(bool open)
    {
        lock (_frontGate) _surfaceFrameOpen = open;
    }

    public FrameCompositor(bool initialNativeCursorMode = true)
    {
        _nativeCursorMode = initialNativeCursorMode ? 1 : 0;
        _pending = _pool.TryTakeSlot() ?? throw new OutOfMemoryException("Failed to initialize pending frame slot.");
    }

    public WaitHandle SlotAvailableWaitHandle => _pool.AvailableWaitHandle;

    public bool NativeCursorMode
    {
        get => Volatile.Read(ref _nativeCursorMode) != 0;
        set
        {
            int next = value ? 1 : 0;
            lock (_cursorGate)
            {
                int prev = Interlocked.Exchange(ref _nativeCursorMode, next);
                if (next != 0)
                    _cursorEmitPending = true;
                if (prev != next)
                    _cursorRevision++;
            }
        }
    }

    public bool SetCursorShape(ReadOnlySpan<byte> bgraPixels, int width, int height, int hotX, int hotY, out bool changed)
    {
        changed = false;
        CursorImage? newCursor = null;
        if (!bgraPixels.IsEmpty)
        {
            if (width <= 0 || height <= 0 || width > HvRdpLimits.MaxCursorDimension || height > HvRdpLimits.MaxCursorDimension)
                return false;
            if (hotX < 0 || hotY < 0 || hotX >= width || hotY >= height)
                return false;
            if (bgraPixels.Length != width * height * 4)
                return false;

            if (!HvRdpCursorUpdate.IsFullyTransparent(bgraPixels))
                newCursor = new CursorImage(width, height, hotX, hotY, bgraPixels.ToArray());
        }

        lock (_cursorGate)
        {
            bool unchanged = newCursor is not null
                ? (_cursor is not null &&
                   _cursor.Width == newCursor.Width &&
                   _cursor.Height == newCursor.Height &&
                   _cursor.HotX == newCursor.HotX &&
                   _cursor.HotY == newCursor.HotY &&
                   _cursor.Pixels.AsSpan().SequenceEqual(newCursor.Pixels))
                : (_cursor is null && _cursorShapeInitialized);

            if (unchanged)
                return true;

            _cursor = newCursor;
            _cursorShapeInitialized = true;
            _cursorRevision++;
            _cursorEmitPending = true;
            changed = true;
            return true;
        }
    }

    public bool SetCursorPosition(int x, int y)
    {
        if (x < 0 || y < 0)
            return false;

        bool nativeMode = NativeCursorMode;
        bool softwareChanged = false;
        lock (_cursorGate)
        {
            if (_cursorX != x || _cursorY != y)
            {
                _cursorX = x;
                _cursorY = y;
                if (!nativeMode)
                {
                    _cursorRevision++;
                    softwareChanged = true;
                }
            }
        }
        return softwareChanged;
    }

    public bool TryPopPendingNativeCursor(out HvRdpCursorUpdate? update)
    {
        update = null;
        lock (_cursorGate)
        {
            if (!_cursorEmitPending || Volatile.Read(ref _nativeCursorMode) == 0)
                return false;

            _cursorEmitPending = false;
            if (_cursor is null)
            {
                update = HvRdpCursorUpdate.Hidden;
            }
            else
            {
                byte[] copy = (byte[])_cursor.Pixels.Clone();
                update = new HvRdpCursorUpdate(_cursor.Width, _cursor.Height, _cursor.HotX, _cursor.HotY, copy);
            }
            return true;
        }
    }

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
        bool forceFull)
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

    public bool SubmitFrame(ReadOnlySpan<byte> pixels, int width, int height, int sourceStride, bool bottomUp)
    {
        var full = new HvRdpRect(0, 0, width, height);
        return SubmitFrameRegions(pixels, width, height, sourceStride, bottomUp, new ReadOnlySpan<HvRdpRect>(in full), forceFull: true);
    }

    public bool SubmitFrameRegions(
        ReadOnlySpan<byte> pixels,
        int width,
        int height,
        int sourceStride,
        bool bottomUp,
        ReadOnlySpan<HvRdpRect> dirtyRects,
        bool forceFull)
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
                return WriteReservedRegions(srcPtr, width, height, sourceStride, bottomUp, dirtyRects, forceFull);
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

    /// <summary>
    /// Produces the next immutable <see cref="HvRdpFrame"/> with one active caller lease, or null if no frame/cursor update is ready.
    /// </summary>
    public HvRdpFrame? ProduceNextFrame()
    {
        lock (_frontGate)
        {
            if (_disposed)
                return null;

            _ = ProduceNextFrameUnderFrontGate(retainForCaller: false);
            if (_frontFrame is null || _lastDispatchedSequence == _frontFrame.Sequence)
                return null;
            _lastDispatchedSequence = _frontFrame.Sequence;
            return _frontFrame.Retain();
        }
    }

    /// <summary>
    /// Advances pending pixels into the front slot without returning an extra caller lease.
    /// </summary>
    public bool PromotePendingToFront()
    {
        lock (_frontGate)
        {
            if (_disposed)
                return false;

            return ProduceNextFrameUnderFrontGate(retainForCaller: false) is not null;
        }
    }

    /// <summary>
    /// Captures the latest complete front frame with an independent lease without copying pixels.
    /// </summary>
    public HvRdpFrame? CaptureLatestFrame()
    {
        lock (_frontGate)
        {
            if (_disposed)
                return null;

            // If pending updates haven't been promoted yet, promote them first so CaptureFrame sees latest pixels.
            _ = ProduceNextFrameUnderFrontGate(retainForCaller: false);
            return _frontFrame?.Retain();
        }
    }

    private HvRdpFrame? ProduceNextFrameUnderFrontGate(bool retainForCaller)
    {
        if (_surfaceFrameOpen) return null;
        CursorImage? cursor;
        int curX, curY;
        ulong cursorRev;
        lock (_cursorGate)
        {
            bool nativeMode = Volatile.Read(ref _nativeCursorMode) != 0;
            cursor = !nativeMode ? _cursor : null;
            curX = _cursorX;
            curY = _cursorY;
            cursorRev = _cursorRevision;
        }

        FrameBufferSlot? targetSlot = null;
        bool captured = false;
        bool dirtyFull = true;
        HvRdpRect dirtyBounds = default;
        HvRdpRect[]? syncRects = null;
        bool needsSync = false;
        bool canReplay = false;
        FrameBufferSlot? syncSource = null;
        ulong syncFromSeq = 0, syncToSeq = 0, newPixelSeq = 0;
        int oldUnderlayX = 0, oldUnderlayY = 0, oldUnderlayW = 0, oldUnderlayH = 0;
        int targetW = 0, targetH = 0;
        bool stillPending;

        lock (_captureGate)
        {
            if (_pendingReady && _pending is not null)
            {
                var prevFront = _front;
                int prevW = _frontFrame?.Width ?? 0;
                int prevH = _frontFrame?.Height ?? 0;
                if (prevFront is not null)
                {
                    oldUnderlayX = prevFront.UnderlayX;
                    oldUnderlayY = prevFront.UnderlayY;
                    oldUnderlayW = prevFront.UnderlayWidth;
                    oldUnderlayH = prevFront.UnderlayHeight;
                }

                var pend = _pending;
                targetW = _pendingWidth;
                targetH = _pendingHeight;
                dirtyFull = _pendingFull || prevFront is null || targetW != prevW || targetH != prevH;
                dirtyBounds = _pendingBounds;

                if (dirtyFull)
                {
                    FrameBufferSlot? replacement;
                    if (prevFront is not null && prevFront.RefCount == 1)
                    {
                        // Recycle sole-owned front slot directly as new pending buffer.
                        replacement = prevFront;
                        _front = null;
                        _frontFrame = null;
                        replacement.ValidPixelSeq = 0;
                        replacement.ValidWidth = 0;
                        replacement.ValidHeight = 0;
                        replacement.UnderlayWidth = 0;
                        replacement.UnderlayHeight = 0;
                    }
                    else
                    {
                        replacement = _pool.TryTakeSlot();
                    }

                    if (replacement is not null)
                    {
                        targetSlot = pend;
                        _pending = replacement;
                        _pendingReady = false;
                        _pendingFull = false;
                        _pendingRects.Clear();
                        captured = true;
                        newPixelSeq = ++_pixelSeq;
                        _historyHead = 0;
                        _historyCount = 0;
                        _historyMinValidSeq = newPixelSeq;
                        _hasBase = true;
                        _baseWidth = targetW;
                        _baseHeight = targetH;
                        targetSlot.ValidPixelSeq = newPixelSeq;
                        targetSlot.ValidWidth = targetW;
                        targetSlot.ValidHeight = targetH;
                    }
                }
                else if (prevFront is not null && prevFront.RefCount == 1)
                {
                    // Fast path: in-place delta update onto sole-owned front slot!
                    RestoreCursorUnderlay(prevFront, prevFront, targetW * 4);
                    prevFront.UnderlayWidth = 0;
                    prevFront.UnderlayHeight = 0;

                    int stride = targetW * 4;
                    syncRects = _pendingRects.ToArray();
                    for (int i = 0; i < syncRects.Length; i++)
                    {
                        var pr = syncRects[i];
                        CopyRectPixels(prevFront.Pixels, stride, pend.Pixels, stride, pr);
                        FillOpaqueAlphaRect(prevFront.Pixels, stride, pr);
                    }

                    newPixelSeq = ++_pixelSeq;
                    PushDirtyHistory(newPixelSeq, syncRects, dirtyBounds);
                    prevFront.ValidPixelSeq = newPixelSeq;
                    prevFront.ValidWidth = targetW;
                    prevFront.ValidHeight = targetH;
                    _hasBase = true;
                    _baseWidth = targetW;
                    _baseHeight = targetH;

                    _pendingRects.Clear();
                    _pendingReady = false;
                    _pendingFull = false;
                    targetSlot = prevFront;
                    _front = null;
                    _frontFrame = null;
                    captured = true;
                }
                else if (prevFront is not null)
                {
                    // External consumer retained prevFront; take a fresh slot from pool and catch up via dirty history.
                    var replacement = _pool.TryTakeSlot();
                    if (replacement is not null)
                    {
                        syncRects = _pendingRects.ToArray();
                        _pendingRects.Clear();
                        syncFromSeq = pend.ValidPixelSeq;
                        syncToSeq = prevFront.ValidPixelSeq;
                        canReplay = pend.ValidWidth == targetW &&
                                    pend.ValidHeight == targetH &&
                                    syncFromSeq >= _historyMinValidSeq &&
                                    syncFromSeq <= syncToSeq;
                        syncSource = prevFront;
                        needsSync = true;

                        targetSlot = pend;
                        _pending = replacement;
                        _pendingReady = false;
                        _pendingFull = false;
                        captured = true;

                        newPixelSeq = ++_pixelSeq;
                        _hasBase = true;
                        _baseWidth = targetW;
                        _baseHeight = targetH;
                        targetSlot.ValidPixelSeq = newPixelSeq;
                        targetSlot.ValidWidth = targetW;
                        targetSlot.ValidHeight = targetH;
                    }
                }
            }

            stillPending = _pendingReady;
        }

        int targetStride = targetW * 4;
        if (captured && targetSlot is not null)
        {
            if (dirtyFull)
            {
                FillOpaqueAlphaRect(targetSlot.Pixels, targetStride, new HvRdpRect(0, 0, targetW, targetH));
            }
            else if (needsSync && syncSource is not null && syncRects is not null)
            {
                if (canReplay)
                {
                    if (targetSlot.UnderlayWidth > 0 && targetSlot.UnderlayHeight > 0)
                    {
                        var uRect = new HvRdpRect(
                            targetSlot.UnderlayX,
                            targetSlot.UnderlayY,
                            targetSlot.UnderlayX + targetSlot.UnderlayWidth,
                            targetSlot.UnderlayY + targetSlot.UnderlayHeight);
                        CopyCleanRectExcluding(targetSlot, targetStride, targetSlot, targetStride, uRect, syncRects);
                    }
                    targetSlot.UnderlayWidth = 0;
                    targetSlot.UnderlayHeight = 0;
                    ReplayDirtyHistory(targetSlot, targetStride, syncSource, targetStride, syncFromSeq, syncToSeq, syncRects);
                }
                else
                {
                    targetSlot.UnderlayWidth = 0;
                    targetSlot.UnderlayHeight = 0;
                    CopyCleanRectExcluding(
                        targetSlot,
                        targetStride,
                        syncSource,
                        targetStride,
                        new HvRdpRect(0, 0, targetW, targetH),
                        syncRects);
                }

                for (int i = 0; i < syncRects.Length; i++)
                    FillOpaqueAlphaRect(targetSlot.Pixels, targetStride, syncRects[i]);

                PushDirtyHistory(newPixelSeq, syncRects, dirtyBounds);
            }
        }

        // Software cursor movement or NativeCursorMode 0<->1 toggle without new guest pixels (Bug #5 fix).
        if (targetSlot is null && !stillPending && _front is not null && _frontFrame is not null && cursorRev != _renderedCursorRevision)
        {
            if (cursor is null && _front.UnderlayWidth == 0)
            {
                _renderedCursorRevision = cursorRev;
                return null;
            }

            var front = _front;
            targetW = _frontFrame.Width;
            targetH = _frontFrame.Height;
            targetStride = targetW * 4;
            oldUnderlayX = front.UnderlayX;
            oldUnderlayY = front.UnderlayY;
            oldUnderlayW = front.UnderlayWidth;
            oldUnderlayH = front.UnderlayHeight;

            if (front.RefCount == 1)
            {
                targetSlot = front;
                _front = null;
                // Keep the descriptor until a visible cursor change replaces it.
                RestoreCursorUnderlay(targetSlot, targetSlot, targetStride);
                targetSlot.UnderlayWidth = 0;
                targetSlot.UnderlayHeight = 0;
            }
            else
            {
                var copySlot = _pool.TryTakeSlot();
                if (copySlot is not null)
                {
                    if (!copySlot.EnsureCapacity(targetStride * targetH))
                    {
                        copySlot.Release();
                        return null;
                    }

                    bool slotReplay = copySlot.ValidWidth == targetW &&
                                      copySlot.ValidHeight == targetH &&
                                      copySlot.ValidPixelSeq >= _historyMinValidSeq &&
                                      copySlot.ValidPixelSeq <= front.ValidPixelSeq;

                    if (slotReplay)
                    {
                        RestoreCursorUnderlay(copySlot, copySlot, targetStride);
                        copySlot.UnderlayWidth = 0;
                        copySlot.UnderlayHeight = 0;
                        ReplayDirtyHistory(copySlot, targetStride, front, targetStride, copySlot.ValidPixelSeq, front.ValidPixelSeq, []);
                    }
                    else
                    {
                        copySlot.UnderlayWidth = 0;
                        copySlot.UnderlayHeight = 0;
                        CopyCleanRectExcluding(copySlot, targetStride, front, targetStride, new HvRdpRect(0, 0, targetW, targetH), []);
                    }

                    copySlot.ValidPixelSeq = front.ValidPixelSeq;
                    copySlot.ValidWidth = targetW;
                    copySlot.ValidHeight = targetH;
                    targetSlot = copySlot;
                }
            }
        }

        if (targetSlot is null)
            return null;

        if (!CompositeSoftwareCursor(targetSlot, targetW, targetH, targetStride, cursor, curX, curY))
        {
            targetSlot.Release();
            return null;
        }

        if (!captured && oldUnderlayW == 0 && targetSlot.UnderlayWidth == 0)
        {
            if (_front is null)
            {
                _front = targetSlot;
            }
            else
            {
                targetSlot.Release();
            }
            _renderedCursorRevision = cursorRev;
            return null;
        }

        bool isFullUpdate = captured && dirtyFull;
        HvRdpRect[] dirtyList;
        if (isFullUpdate)
        {
            dirtyList = [new HvRdpRect(0, 0, targetW, targetH)];
        }
        else
        {
            var list = new List<HvRdpRect>((syncRects?.Length ?? 0) + 2);
            if (captured && syncRects is not null)
                list.AddRange(syncRects);
            if (oldUnderlayW > 0 && oldUnderlayH > 0)
                list.Add(new HvRdpRect(oldUnderlayX, oldUnderlayY, oldUnderlayX + oldUnderlayW, oldUnderlayY + oldUnderlayH));
            if (targetSlot.UnderlayWidth > 0 && targetSlot.UnderlayHeight > 0)
            {
                var curRect = new HvRdpRect(
                    targetSlot.UnderlayX,
                    targetSlot.UnderlayY,
                    targetSlot.UnderlayX + targetSlot.UnderlayWidth,
                    targetSlot.UnderlayY + targetSlot.UnderlayHeight);
                if (list.Count == 0 || list[^1] != curRect)
                    list.Add(curRect);
            }
            dirtyList = list.ToArray();
        }

        HvRdpRect damageBounds = default;
        for (int i = 0; i < dirtyList.Length; i++)
            damageBounds = i == 0 ? dirtyList[i] : damageBounds.UnionBounds(dirtyList[i]);

        var updateKind = isFullUpdate
            ? HvRdpFrameUpdateKind.Full
            : (dirtyList.Length > 0 ? HvRdpFrameUpdateKind.Delta : HvRdpFrameUpdateKind.Unchanged);

        long baseSeq = _sequence;
        long nextSeq = ++_sequence;

        // _front owns targetSlot's initial refCount=1.
        var previousFront = _front;
        _front = targetSlot;
        _renderedCursorRevision = cursorRev;
        _frontFrame = new HvRdpFrame(
            targetSlot,
            targetW,
            targetH,
            targetStride,
            targetStride * targetH,
            nextSeq,
            baseSeq,
            damageBounds,
            updateKind,
            dirtyList,
            []);

        previousFront?.Release();
        return retainForCaller ? _frontFrame.Retain() : _frontFrame;
    }

    // Keep allocation leases and the public frame sequence across a transport change.
    internal void ResetConnection()
    {
        lock (_frontGate)
        {
            lock (_captureGate)
            {
                _frontFrame = null;
                _surfaceFrameOpen = false;
                _pendingReady = _pendingFull = _hasBase = false;
                _pendingRects.Clear();
                _historyHead = _historyCount = 0;
                _historyMinValidSeq = _pixelSeq;
            }
            lock (_cursorGate)
            {
                _cursor = null;
                _cursorX = _cursorY = 0;
                _cursorShapeInitialized = _cursorEmitPending = false;
                _renderedCursorRevision = _cursorRevision;
            }
        }
    }

    public void Dispose()
    {
        FrameBufferSlot? pending;
        FrameBufferSlot? front;
        lock (_frontGate)
        {
            lock (_captureGate)
            {
                if (_disposed)
                    return;
                _disposed = true;
                pending = _pending;
                _pending = null;
                front = _front;
                _front = null;
                _frontFrame = null;
            }
        }

        pending?.Release();
        front?.Release();
        _pool.Close();
    }

    private void PushDirtyHistory(ulong pixelSeq, ReadOnlySpan<HvRdpRect> rects, HvRdpRect bbox)
    {
        if (rects.Length is > 0 and <= 8)
        {
            for (int i = 0; i < rects.Length; i++)
                PushSingleHistoryRect(pixelSeq, rects[i]);
        }
        else if (!bbox.IsEmpty)
        {
            PushSingleHistoryRect(pixelSeq, bbox);
        }
    }

    private void PushSingleHistoryRect(ulong pixelSeq, HvRdpRect rect)
    {
        if (rect.IsEmpty)
            return;
        int idx = (_historyHead + _historyCount) % DirtyHistoryMax;
        if (_historyCount == DirtyHistoryMax)
        {
            ulong dropped = _history[_historyHead].PixelSeq;
            if (dropped > _historyMinValidSeq)
                _historyMinValidSeq = dropped;
            _historyHead = (_historyHead + 1) % DirtyHistoryMax;
        }
        else
        {
            _historyCount++;
        }
        _history[idx] = new DirtyHistoryEntry(pixelSeq, rect);
    }

    private void ReplayDirtyHistory(
        FrameBufferSlot target,
        int targetStride,
        FrameBufferSlot source,
        int sourceStride,
        ulong fromPixelSeq,
        ulong toPixelSeq,
        ReadOnlySpan<HvRdpRect> exclusions)
    {
        if (toPixelSeq <= fromPixelSeq || _historyCount == 0)
            return;

        for (int i = 0; i < _historyCount; i++)
        {
            int idx = (_historyHead + i) % DirtyHistoryMax;
            var entry = _history[idx];
            if (entry.PixelSeq > fromPixelSeq && entry.PixelSeq <= toPixelSeq)
            {
                CopyCleanRectExcluding(target, targetStride, source, sourceStride, entry.Rect, exclusions);
            }
        }
    }

    private static void AppendCoalescedRect(List<HvRdpRect> list, HvRdpRect rect)
    {
        if (rect.IsEmpty)
            return;
        int scanStart = Math.Max(0, list.Count - 32);
        for (int i = list.Count - 1; i >= scanStart; i--)
        {
            var e = list[i];
            if (e.Contains(rect))
                return;
            if (rect.Contains(e))
            {
                list[i] = rect;
                return;
            }
            if (e.Top == rect.Top && e.Bottom == rect.Bottom && !(rect.Right < e.Left || rect.Left > e.Right))
            {
                list[i] = new HvRdpRect(Math.Min(e.Left, rect.Left), e.Top, Math.Max(e.Right, rect.Right), e.Bottom);
                return;
            }
            if (e.Left == rect.Left && e.Right == rect.Right && !(rect.Bottom < e.Top || rect.Top > e.Bottom))
            {
                list[i] = new HvRdpRect(e.Left, Math.Min(e.Top, rect.Top), e.Right, Math.Max(e.Bottom, rect.Bottom));
                return;
            }
        }
        list.Add(rect);
    }

    private static void CopyRectFromSource(
        byte* dstPixels,
        int dstStride,
        int dstHeight,
        byte* srcPixels,
        int srcStride,
        bool bottomUp,
        HvRdpRect rect)
    {
        if (rect.IsEmpty)
            return;

        int rowBytes = rect.Width * 4;
        if (!bottomUp && rect.Left == 0 && dstStride == rowBytes && srcStride == rowBytes)
        {
            Buffer.MemoryCopy(
                srcPixels + (long)rect.Top * rowBytes,
                dstPixels + (long)rect.Top * rowBytes,
                (long)rect.Height * rowBytes,
                (long)rect.Height * rowBytes);
            return;
        }

        for (int y = rect.Top; y < rect.Bottom; y++)
        {
            int srcY = bottomUp ? (dstHeight - 1 - y) : y;
            Buffer.MemoryCopy(
                srcPixels + (long)srcY * srcStride + (long)rect.Left * 4,
                dstPixels + (long)y * dstStride + (long)rect.Left * 4,
                rowBytes,
                rowBytes);
        }
    }

    private static void CopyRectPixels(byte* dst, int dstStride, byte* src, int srcStride, HvRdpRect rect)
    {
        if (rect.IsEmpty)
            return;
        int rowBytes = rect.Width * 4;
        for (int y = rect.Top; y < rect.Bottom; y++)
        {
            Buffer.MemoryCopy(
                src + (long)y * srcStride + (long)rect.Left * 4,
                dst + (long)y * dstStride + (long)rect.Left * 4,
                rowBytes,
                rowBytes);
        }
    }

    private static void CopyCleanSpan(
        byte* targetRow,
        FrameBufferSlot source,
        int sourceStride,
        FrameBufferSlot target,
        int y,
        int x0,
        int x1)
    {
        if (x1 <= x0)
            return;

        if (ReferenceEquals(source, target))
        {
            byte* underlay = source.CursorUnderlay + ((long)(y - source.UnderlayY) * source.UnderlayWidth + (x0 - source.UnderlayX)) * 4;
            Buffer.MemoryCopy(underlay, targetRow + (long)x0 * 4, (x1 - x0) * 4, (x1 - x0) * 4);
            return;
        }

        if (source.UnderlayWidth > 0 && source.UnderlayHeight > 0 &&
            y >= source.UnderlayY && y < source.UnderlayY + source.UnderlayHeight)
        {
            int cx0 = source.UnderlayX;
            int cx1 = cx0 + source.UnderlayWidth;
            if (x1 > cx0 && x0 < cx1)
            {
                if (x0 < cx0)
                {
                    int preBytes = (cx0 - x0) * 4;
                    Buffer.MemoryCopy(source.Pixels + (long)y * sourceStride + (long)x0 * 4, targetRow + (long)x0 * 4, preBytes, preBytes);
                }
                int ux0 = Math.Max(x0, cx0);
                int ux1 = Math.Min(x1, cx1);
                int uBytes = (ux1 - ux0) * 4;
                byte* underlay = source.CursorUnderlay + ((long)(y - source.UnderlayY) * source.UnderlayWidth + (ux0 - cx0)) * 4;
                Buffer.MemoryCopy(underlay, targetRow + (long)ux0 * 4, uBytes, uBytes);
                if (cx1 < x1)
                {
                    int postBytes = (x1 - cx1) * 4;
                    Buffer.MemoryCopy(source.Pixels + (long)y * sourceStride + (long)cx1 * 4, targetRow + (long)cx1 * 4, postBytes, postBytes);
                }
                return;
            }
        }

        int bytes = (x1 - x0) * 4;
        Buffer.MemoryCopy(source.Pixels + (long)y * sourceStride + (long)x0 * 4, targetRow + (long)x0 * 4, bytes, bytes);
    }

    private static void CopyCleanRectExcluding(
        FrameBufferSlot target,
        int targetStride,
        FrameBufferSlot source,
        int sourceStride,
        HvRdpRect rect,
        ReadOnlySpan<HvRdpRect> exclusions)
    {
        if (rect.IsEmpty)
            return;

        for (int y = rect.Top; y < rect.Bottom; y++)
        {
            byte* targetRow = target.Pixels + (long)y * targetStride;
            if (exclusions.IsEmpty)
            {
                CopyCleanSpan(targetRow, source, sourceStride, target, y, rect.Left, rect.Right);
                continue;
            }

            int cur = rect.Left;
            int x1 = rect.Right;
            while (cur < x1)
            {
                int bestL = x1;
                int bestR = cur;
                for (int i = 0; i < exclusions.Length; i++)
                {
                    var ex = exclusions[i];
                    if (ex.Top <= y && y < ex.Bottom && ex.Right > cur && ex.Left < bestL)
                    {
                        bestL = ex.Left;
                        bestR = ex.Right;
                    }
                }
                if (bestL > cur)
                {
                    int segEnd = Math.Min(x1, bestL);
                    CopyCleanSpan(targetRow, source, sourceStride, target, y, cur, segEnd);
                }
                cur = bestL >= x1 ? x1 : bestR;
            }
        }
    }

    private static void RestoreCursorUnderlay(FrameBufferSlot target, FrameBufferSlot source, int stride)
    {
        if (source.UnderlayWidth <= 0 || source.UnderlayHeight <= 0 || source.CursorUnderlay == null)
            return;

        int rowBytes = source.UnderlayWidth * 4;
        for (int row = 0; row < source.UnderlayHeight; row++)
        {
            Buffer.MemoryCopy(
                source.CursorUnderlay + (long)row * rowBytes,
                target.Pixels + (long)(source.UnderlayY + row) * stride + (long)source.UnderlayX * 4,
                rowBytes,
                rowBytes);
        }
    }

    private static bool CompositeSoftwareCursor(
        FrameBufferSlot slot,
        int frameWidth,
        int frameHeight,
        int stride,
        CursorImage? cursor,
        int x,
        int y)
    {
        slot.UnderlayWidth = 0;
        slot.UnderlayHeight = 0;
        if (cursor is null)
            return true;

        int dx = x - cursor.HotX;
        int dy = y - cursor.HotY;
        int left = Math.Max(0, dx);
        int top = Math.Max(0, dy);
        int right = Math.Min(frameWidth, dx + cursor.Width);
        int bottom = Math.Min(frameHeight, dy + cursor.Height);
        if (left >= right || top >= bottom)
            return true;

        int w = right - left;
        int h = bottom - top;
        int bytes = w * h * 4;
        if (!slot.EnsureUnderlayCapacity(bytes))
            return false;

        slot.UnderlayX = left;
        slot.UnderlayY = top;
        slot.UnderlayWidth = w;
        slot.UnderlayHeight = h;

        fixed (byte* curBase = cursor.Pixels)
        {
            for (int row = 0; row < h; row++)
            {
                byte* dst = slot.Pixels + (long)(top + row) * stride + (long)left * 4;
                Buffer.MemoryCopy(dst, slot.CursorUnderlay + (long)row * w * 4, w * 4, w * 4);

                byte* src = curBase + ((long)(top + row - dy) * cursor.Width + (left - dx)) * 4;
                for (int col = 0; col < w; col++)
                {
                    uint a = src[col * 4 + 3];
                    uint invA = 255u - a;
                    dst[col * 4 + 0] = (byte)((src[col * 4 + 0] * a + dst[col * 4 + 0] * invA) / 255u);
                    dst[col * 4 + 1] = (byte)((src[col * 4 + 1] * a + dst[col * 4 + 1] * invA) / 255u);
                    dst[col * 4 + 2] = (byte)((src[col * 4 + 2] * a + dst[col * 4 + 2] * invA) / 255u);
                    dst[col * 4 + 3] = 255;
                }
            }
        }

        return true;
    }

    internal static void FillOpaqueAlphaRect(byte* pixels, int stride, HvRdpRect rect)
    {
        if (rect.IsEmpty || pixels == null)
            return;

        if (rect.Left == 0 && rect.Width * 4 == stride)
        {
            FillOpaqueAlphaContiguous(pixels + (long)rect.Top * stride, rect.Height * stride);
            return;
        }

        int rowBytes = rect.Width * 4;
        for (int y = rect.Top; y < rect.Bottom; y++)
        {
            FillOpaqueAlphaContiguous(pixels + (long)y * stride + (long)rect.Left * 4, rowBytes);
        }
    }

    private static void FillOpaqueAlphaContiguous(byte* ptr, int byteCount)
    {
        int offset = 0;
        if (Vector256.IsHardwareAccelerated && byteCount >= 32)
        {
            Vector256<uint> mask = Vector256.Create(0xFF000000u);
            for (; offset <= byteCount - 32; offset += 32)
            {
                var v = Vector256.Load((uint*)(ptr + offset));
                Vector256.BitwiseOr(v, mask).Store((uint*)(ptr + offset));
            }
        }
        else if (Vector128.IsHardwareAccelerated && byteCount >= 16)
        {
            Vector128<uint> mask = Vector128.Create(0xFF000000u);
            for (; offset <= byteCount - 16; offset += 16)
            {
                var v = Vector128.Load((uint*)(ptr + offset));
                Vector128.BitwiseOr(v, mask).Store((uint*)(ptr + offset));
            }
        }

        for (; offset <= byteCount - 8; offset += 8)
        {
            ulong* p64 = (ulong*)(ptr + offset);
            *p64 |= 0xFF000000FF000000UL;
        }

        for (int i = offset + 3; i < byteCount; i += 4)
        {
            ptr[i] = 255;
        }
    }
}

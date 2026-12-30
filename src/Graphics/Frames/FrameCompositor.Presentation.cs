namespace HvRDP.Memory;

internal sealed unsafe partial class FrameCompositor
{
    // Repeated captures often have identical damage. Never mutate a snapshot
    // after handing it to a frame, even when the previous slot is exclusive.
    private HvRdpRect[] _singleDamage = [];

    private HvRdpRect[] SingleDamage(HvRdpRect rect)
    {
        if (_singleDamage.Length == 0 || _singleDamage[0] != rect)
            _singleDamage = [rect];
        return _singleDamage;
    }

    private HvRdpRect[] SnapshotPending() =>
        _pendingRects.Count == 1 ? SingleDamage(_pendingRects[0]) : _pendingRects.ToArray();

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
        bool capturedRefinement = false;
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
                        replacement = _pool.TryTakeSlot(prevFront);
                    }

                    if (replacement is not null)
                    {
                        targetSlot = pend;
                        _pending = replacement;
                        _pendingReady = false;
                        _pendingFull = false;
                        capturedRefinement = !_pendingHasNewContent;
                        _pendingHasNewContent = false;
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
                    // Restore clean pixels before either reusing or exchanging the front.
                    RestoreCursorUnderlay(prevFront, prevFront, targetW * 4);
                    prevFront.UnderlayWidth = 0;
                    prevFront.UnderlayHeight = 0;

                    int stride = targetW * 4;
                    syncRects = SnapshotPending();
                    if (syncRects.Length == 1 && (long)syncRects[0].Width * syncRects[0].Height * 2 > (long)targetW * targetH)
                    {
                        // The delta is already in pend. Fill only the four disjoint clean bands.
                        var pr = syncRects[0];
                        pend.UnderlayWidth = pend.UnderlayHeight = 0;
                        CopyRectPixels(pend.Pixels, stride, prevFront.Pixels, stride, new(0, 0, targetW, pr.Top));
                        CopyRectPixels(pend.Pixels, stride, prevFront.Pixels, stride, new(0, pr.Bottom, targetW, targetH));
                        CopyRectPixels(pend.Pixels, stride, prevFront.Pixels, stride, new(0, pr.Top, pr.Left, pr.Bottom));
                        CopyRectPixels(pend.Pixels, stride, prevFront.Pixels, stride, new(pr.Right, pr.Top, targetW, pr.Bottom));
                        targetSlot = pend;
                        _pending = prevFront;
                        prevFront.ValidPixelSeq = 0;
                        prevFront.ValidWidth = prevFront.ValidHeight = 0;
                    }
                    else
                    {
                        foreach (var pr in syncRects)
                            CopyRectPixels(prevFront.Pixels, stride, pend.Pixels, stride, pr);
                        targetSlot = prevFront;
                    }

                    newPixelSeq = ++_pixelSeq;
                    PushDirtyHistory(newPixelSeq, syncRects, dirtyBounds);
                    targetSlot.ValidPixelSeq = newPixelSeq;
                    targetSlot.ValidWidth = targetW;
                    targetSlot.ValidHeight = targetH;
                    _hasBase = true;
                    _baseWidth = targetW;
                    _baseHeight = targetH;

                    _pendingRects.Clear();
                    _pendingReady = false;
                    _pendingFull = false;
                    capturedRefinement = !_pendingHasNewContent;
                    _pendingHasNewContent = false;
                    _front = null;
                    _frontFrame = null;
                    captured = true;
                }
                else if (prevFront is not null)
                {
                    // External consumer retained prevFront; take a fresh slot from pool and catch up via dirty history.
                    var replacement = _pool.TryTakeSlot(prevFront);
                    if (replacement is not null)
                    {
                        syncRects = SnapshotPending();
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
                        capturedRefinement = !_pendingHasNewContent;
                        _pendingHasNewContent = false;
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
        if (captured && targetSlot is not null && needsSync && syncSource is not null && syncRects is not null)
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

            PushDirtyHistory(newPixelSeq, syncRects, dirtyBounds);
        }

        // Software cursor movement or NativeCursorMode 0<->1 toggle without new virtual machine pixels.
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
                var copySlot = _pool.TryTakeSlot(front);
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
            dirtyList = SingleDamage(new HvRdpRect(0, 0, targetW, targetH));
        }
        else if (oldUnderlayW == 0 && targetSlot.UnderlayWidth == 0)
        {
            dirtyList = syncRects ?? [];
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
            [],
            isRefinement: captured && capturedRefinement);

        previousFront?.Release();
        return retainForCaller ? _frontFrame.Retain() : _frontFrame;
    }
}

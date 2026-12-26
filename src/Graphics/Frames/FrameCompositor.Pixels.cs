using System.Runtime.Intrinsics;

namespace HvRDP.Memory;

internal sealed unsafe partial class FrameCompositor
{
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

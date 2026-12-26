namespace HvRDP.Codecs;

/// <summary>
/// Overflow-safe 64-bit checked geometry, stride, and buffer bounds validator,
/// paired with a Y-X banded non-overlapping <see cref="Region16"/> set.
/// </summary>
internal static class CheckedRect
{
    public static bool TryValidateSurface(int width, int height, int maxBytes, out int stride, out int totalBytes)
    {
        stride = 0;
        totalBytes = 0;
        if (width <= 0 || height <= 0 || width > HvRdpLimits.MaxSurfaceDimension || height > HvRdpLimits.MaxSurfaceDimension)
            return false;
        if (maxBytes <= 0)
            return false;

        ulong rowBytes = (ulong)(uint)width * 4UL;
        ulong bytes = rowBytes * (ulong)(uint)height;
        if (rowBytes > int.MaxValue || bytes > (ulong)(uint)maxBytes || bytes > int.MaxValue)
            return false;

        stride = (int)rowBytes;
        totalBytes = (int)bytes;
        return true;
    }

    public static bool TryValidate(int x, int y, int width, int height, int surfaceWidth, int surfaceHeight, out HvRdpRect rect)
    {
        rect = default;
        if (x < 0 || y < 0 || width <= 0 || height <= 0 || surfaceWidth <= 0 || surfaceHeight <= 0)
            return false;
        if (surfaceWidth > HvRdpLimits.MaxSurfaceDimension || surfaceHeight > HvRdpLimits.MaxSurfaceDimension)
            return false;

        ulong right = (ulong)(uint)x + (ulong)(uint)width;
        ulong bottom = (ulong)(uint)y + (ulong)(uint)height;
        if (right > (ulong)(uint)surfaceWidth || bottom > (ulong)(uint)surfaceHeight)
            return false;

        rect = new HvRdpRect(x, y, (int)right, (int)bottom);
        return true;
    }

    public static bool TryValidateBounds(int left, int top, int right, int bottom, int surfaceWidth, int surfaceHeight, out HvRdpRect rect)
    {
        rect = default;
        if (left < 0 || top < 0 || right <= left || bottom <= top || surfaceWidth <= 0 || surfaceHeight <= 0)
            return false;
        if (surfaceWidth > HvRdpLimits.MaxSurfaceDimension || surfaceHeight > HvRdpLimits.MaxSurfaceDimension)
            return false;
        if (right > surfaceWidth || bottom > surfaceHeight)
            return false;

        rect = new HvRdpRect(left, top, right, bottom);
        return true;
    }

    public static bool TryClamp(int left, int top, int right, int bottom, int surfaceWidth, int surfaceHeight, out HvRdpRect rect)
    {
        rect = default;
        if (surfaceWidth <= 0 || surfaceHeight <= 0 ||
            surfaceWidth > HvRdpLimits.MaxSurfaceDimension || surfaceHeight > HvRdpLimits.MaxSurfaceDimension)
        {
            return false;
        }

        int l = Math.Clamp(left, 0, surfaceWidth);
        int t = Math.Clamp(top, 0, surfaceHeight);
        int r = Math.Clamp(right, l, surfaceWidth);
        int b = Math.Clamp(bottom, t, surfaceHeight);
        if (r <= l || b <= t)
            return false;

        rect = new HvRdpRect(l, t, r, b);
        return true;
    }

    public static bool TryComputeBufferWindow(
        int x,
        int y,
        int width,
        int height,
        int stride,
        int bufferLength,
        out int startOffset,
        out int rowBytes)
    {
        startOffset = 0;
        rowBytes = 0;
        if (x < 0 || y < 0 || width <= 0 || height <= 0 || stride <= 0 || bufferLength <= 0)
            return false;

        ulong rb = (ulong)(uint)width * 4UL;
        ulong xOff = (ulong)(uint)x * 4UL;
        if (xOff + rb > (ulong)(uint)stride || rb > int.MaxValue)
            return false;

        ulong firstRow = (ulong)(uint)y * (ulong)(uint)stride + xOff;
        ulong lastRowEnd = ((ulong)(uint)y + (ulong)(uint)height - 1UL) * (ulong)(uint)stride + xOff + rb;
        if (firstRow > int.MaxValue || lastRowEnd > (ulong)(uint)bufferLength)
            return false;

        startOffset = (int)firstRow;
        rowBytes = (int)rb;
        return true;
    }

    public static bool TryGetRowSpan(
        Span<byte> buffer,
        int stride,
        int x,
        int y,
        int pixelCount,
        out Span<byte> row)
    {
        row = default;
        if (!TryComputeBufferWindow(x, y, pixelCount, 1, stride, buffer.Length, out int offset, out int rowBytes))
            return false;

        row = buffer.Slice(offset, rowBytes);
        return true;
    }

    public static bool TryGetRowSpan(
        ReadOnlySpan<byte> buffer,
        int stride,
        int x,
        int y,
        int pixelCount,
        out ReadOnlySpan<byte> row)
    {
        row = default;
        if (!TryComputeBufferWindow(x, y, pixelCount, 1, stride, buffer.Length, out int offset, out int rowBytes))
            return false;

        row = buffer.Slice(offset, rowBytes);
        return true;
    }
}

/// <summary>
/// Maintains a normalized, non-overlapping Y-X banded set of rectangles (non-overlapping Y-X band decomposition).
/// Ensures tile clipping and GPU uploads never overwrite gap pixels outside the exact region.
/// </summary>
internal sealed class Region16
{
    private HvRdpRect[] _rects = [];
    private int _count;
    private HvRdpRect _extents;

    public bool IsEmpty => _count == 0;
    public int Count => _count;
    public HvRdpRect Extents => _extents;
    public ReadOnlySpan<HvRdpRect> Rectangles => _rects.AsSpan(0, _count);

    public void Clear()
    {
        _count = 0;
        _extents = default;
    }

    public void SetRect(HvRdpRect rect)
    {
        if (rect.IsEmpty)
        {
            Clear();
            return;
        }
        EnsureCapacity(1);
        _rects[0] = rect;
        _count = 1;
        _extents = rect;
    }

    public void UnionRect(HvRdpRect rect)
    {
        if (rect.IsEmpty)
            return;
        if (_count == 0)
        {
            SetRect(rect);
            return;
        }
        if (_count == 1 && _rects[0].Contains(rect))
            return;
        if (rect.Contains(_extents))
        {
            SetRect(rect);
            return;
        }

        // Collect all Y-band split boundaries from existing rectangles and the new rectangle.
        int maxBoundaries = (_count + 1) * 2;
        int[] ys = new int[maxBoundaries];
        int yCount = 0;
        for (int i = 0; i < _count; i++)
        {
            ys[yCount++] = _rects[i].Top;
            ys[yCount++] = _rects[i].Bottom;
        }
        ys[yCount++] = rect.Top;
        ys[yCount++] = rect.Bottom;
        Array.Sort(ys, 0, yCount);

        int uniqueY = 0;
        for (int i = 0; i < yCount; i++)
        {
            if (uniqueY == 0 || ys[i] != ys[uniqueY - 1])
                ys[uniqueY++] = ys[i];
        }

        var output = new List<HvRdpRect>(_count + 4);
        var xSpans = new List<(int Left, int Right)>(_count + 1);

        for (int b = 0; b + 1 < uniqueY; b++)
        {
            int bandTop = ys[b];
            int bandBottom = ys[b + 1];
            if (bandBottom <= bandTop)
                continue;

            xSpans.Clear();
            for (int i = 0; i < _count; i++)
            {
                var r = _rects[i];
                if (r.Top <= bandTop && r.Bottom >= bandBottom)
                    xSpans.Add((r.Left, r.Right));
            }
            if (rect.Top <= bandTop && rect.Bottom >= bandBottom)
                xSpans.Add((rect.Left, rect.Right));

            if (xSpans.Count == 0)
                continue;

            xSpans.Sort(static (a, b) => a.Left != b.Left ? a.Left.CompareTo(b.Left) : a.Right.CompareTo(b.Right));

            int bandStartIdx = output.Count;
            var cur = xSpans[0];
            for (int i = 1; i < xSpans.Count; i++)
            {
                var next = xSpans[i];
                if (next.Left <= cur.Right)
                {
                    cur.Right = Math.Max(cur.Right, next.Right);
                }
                else
                {
                    output.Add(new HvRdpRect(cur.Left, bandTop, cur.Right, bandBottom));
                    cur = next;
                }
            }
            output.Add(new HvRdpRect(cur.Left, bandTop, cur.Right, bandBottom));

            // Coalesce with immediately preceding Y-band if X intervals match identically.
            int bandCount = output.Count - bandStartIdx;
            if (bandStartIdx >= bandCount && bandCount > 0)
            {
                int prevBandStart = bandStartIdx - bandCount;
                bool canMergeVertically = output[prevBandStart].Bottom == bandTop &&
                    (prevBandStart == 0 || output[prevBandStart - 1].Top != output[prevBandStart].Top);
                if (canMergeVertically)
                {
                    int prevBandTop = output[prevBandStart].Top;
                    for (int k = 0; k < bandCount; k++)
                    {
                        var prevR = output[prevBandStart + k];
                        var currR = output[bandStartIdx + k];
                        if (prevR.Top != prevBandTop || prevR.Bottom != bandTop ||
                            prevR.Left != currR.Left || prevR.Right != currR.Right)
                        {
                            canMergeVertically = false;
                            break;
                        }
                    }
                    if (canMergeVertically)
                    {
                        for (int k = 0; k < bandCount; k++)
                        {
                            var prevR = output[prevBandStart + k];
                            output[prevBandStart + k] = new HvRdpRect(prevR.Left, prevBandTop, prevR.Right, bandBottom);
                        }
                        output.RemoveRange(bandStartIdx, bandCount);
                    }
                }
            }
        }

        CommitList(output);
    }

    public void IntersectRect(HvRdpRect clip, Region16 destination)
    {
        destination.Clear();
        if (clip.IsEmpty || _count == 0 || !clip.Intersects(_extents))
            return;

        destination.EnsureCapacity(_count);
        int outCount = 0;
        HvRdpRect bounds = default;
        for (int i = 0; i < _count; i++)
        {
            var inter = _rects[i].Intersect(clip);
            if (!inter.IsEmpty)
            {
                destination._rects[outCount++] = inter;
                bounds = outCount == 1 ? inter : bounds.UnionBounds(inter);
            }
        }
        destination._count = outCount;
        destination._extents = bounds;
    }

    private void CommitList(List<HvRdpRect> list)
    {
        if (list.Count == 0)
        {
            Clear();
            return;
        }
        EnsureCapacity(list.Count);
        HvRdpRect bounds = list[0];
        for (int i = 0; i < list.Count; i++)
        {
            _rects[i] = list[i];
            if (i > 0)
                bounds = bounds.UnionBounds(list[i]);
        }
        _count = list.Count;
        _extents = bounds;
    }

    private void EnsureCapacity(int required)
    {
        if (_rects.Length >= required)
            return;
        int next = Math.Max(8, _rects.Length * 2);
        if (next < required)
            next = required;
        Array.Resize(ref _rects, next);
    }
}

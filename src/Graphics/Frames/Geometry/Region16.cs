namespace HvRDP.Codecs;

/// <summary>
/// Maintains a normalized, non-overlapping Y-X banded set of rectangles (non-overlapping Y-X band decomposition).
/// Ensures tile clipping and GPU uploads never overwrite gap pixels outside the exact region.
/// </summary>
internal sealed class Region16
{
    private HvRdpRect[] _rects = [];
    private int[] _boundaries = [];
    private readonly List<HvRdpRect> _bands = [];
    private readonly List<(int Left, int Right)> _spans = [];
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

        Combine(Rectangles, rect);
    }

    // The caller has already validated and clipped each rectangle. One band
    // sweep handles all outstanding frames without rebuilding after every insert.
    internal void SetUnion(ReadOnlySpan<HvRdpRect> rects)
    {
        if (rects.IsEmpty) Clear();
        else if (rects.Length == 1) SetRect(rects[0]);
        else Combine(rects[1..], rects[0]);
    }

    private void Combine(ReadOnlySpan<HvRdpRect> existing, HvRdpRect rect)
    {
        int maxBoundaries = (existing.Length + 1) * 2;
        if (_boundaries.Length < maxBoundaries)
            _boundaries = new int[Math.Max(maxBoundaries, _boundaries.Length * 2)];
        int[] ys = _boundaries;
        int yCount = 0;
        for (int i = 0; i < existing.Length; i++)
        {
            ys[yCount++] = existing[i].Top;
            ys[yCount++] = existing[i].Bottom;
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

        var output = _bands;
        output.Clear();
        var xSpans = _spans;

        for (int b = 0; b + 1 < uniqueY; b++)
        {
            int bandTop = ys[b];
            int bandBottom = ys[b + 1];
            if (bandBottom <= bandTop)
                continue;

            xSpans.Clear();
            for (int i = 0; i < existing.Length; i++)
            {
                var r = existing[i];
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

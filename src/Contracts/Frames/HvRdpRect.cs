namespace HvRDP;

/// <summary>
/// Axis-aligned rectangle in desktop pixel coordinates with exclusive right and bottom edges.
/// </summary>
/// <param name="Left">Inclusive left X coordinate.</param>
/// <param name="Top">Inclusive top Y coordinate.</param>
/// <param name="Right">Exclusive right X coordinate.</param>
/// <param name="Bottom">Exclusive bottom Y coordinate.</param>
public readonly record struct HvRdpRect(int Left, int Top, int Right, int Bottom)
{
    /// <summary>Rectangle width in pixels, clamped to zero when empty.</summary>
    public int Width => Right > Left ? Right - Left : 0;
    /// <summary>Rectangle height in pixels, clamped to zero when empty.</summary>
    public int Height => Bottom > Top ? Bottom - Top : 0;
    /// <summary>Indicates whether the rectangle has zero or negative area.</summary>
    public bool IsEmpty => Right <= Left || Bottom <= Top;

    /// <summary>Returns <see langword="true"/> when the rectangle lies completely within `[0..surfaceWidth] × [0..surfaceHeight]`.</summary>
    public bool IsWithin(int surfaceWidth, int surfaceHeight)
        => surfaceWidth >= 0 && surfaceHeight >= 0 &&
           Left >= 0 && Top >= 0 &&
           Right >= Left && Bottom >= Top &&
           Right <= surfaceWidth && Bottom <= surfaceHeight;

    /// <summary>Returns <see langword="true"/> when this rectangle is non-empty and completely encloses <paramref name="other"/>.</summary>
    public bool Contains(HvRdpRect other)
        => !IsEmpty && !other.IsEmpty &&
           Left <= other.Left && Top <= other.Top &&
           Right >= other.Right && Bottom >= other.Bottom;

    /// <summary>Returns <see langword="true"/> when this rectangle shares positive area with <paramref name="other"/>.</summary>
    public bool Intersects(HvRdpRect other)
        => !IsEmpty && !other.IsEmpty &&
           Left < other.Right && Right > other.Left &&
           Top < other.Bottom && Bottom > other.Top;

    /// <summary>Computes the overlapping rectangle between this instance and <paramref name="other"/>, or <see langword="default"/> if disjoint.</summary>
    public HvRdpRect Intersect(HvRdpRect other)
    {
        int l = Math.Max(Left, other.Left);
        int t = Math.Max(Top, other.Top);
        int r = Math.Min(Right, other.Right);
        int b = Math.Min(Bottom, other.Bottom);
        return (r > l && b > t) ? new HvRdpRect(l, t, r, b) : default;
    }

    /// <summary>Computes the smallest bounding rectangle enclosing both non-empty rectangles.</summary>
    public HvRdpRect UnionBounds(HvRdpRect other)
    {
        if (IsEmpty) return other;
        if (other.IsEmpty) return this;
        return new HvRdpRect(
            Math.Min(Left, other.Left),
            Math.Min(Top, other.Top),
            Math.Max(Right, other.Right),
            Math.Max(Bottom, other.Bottom));
    }
}

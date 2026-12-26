using HvRDP.Memory;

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

/// <summary>
/// Intra-frame surface copy operation recorded for an incremental frame update.
/// </summary>
/// <param name="SourceX">Source top-left X coordinate.</param>
/// <param name="SourceY">Source top-left Y coordinate.</param>
/// <param name="Destination">Destination rectangle.</param>
public readonly record struct HvRdpFrameMove(int SourceX, int SourceY, HvRdpRect Destination);

/// <summary>
/// Describes how a committed <see cref="HvRdpFrame"/> differs from its predecessor.
/// </summary>
public enum HvRdpFrameUpdateKind : byte
{
    /// <summary>Desktop pixels did not change (for example, cursor-only update).</summary>
    Unchanged = 0,
    /// <summary>Incremental update relative to <see cref="HvRdpFrame.BaseSequence"/>.</summary>
    Delta = 1,
    /// <summary>Full desktop refresh.</summary>
    Full = 2,
}

/// <summary>
/// Reference-counted lease over an immutable 64-byte-aligned top-down BGRA32 desktop frame buffer.
/// </summary>
/// <remarks>
/// Retaining a lease via <see cref="Retain"/> keeps the underlying unmanaged pixel buffer valid and immutable
/// independently of <see cref="HvRdpSession"/> lifetime until the final lease is disposed.
/// </remarks>
public sealed unsafe class HvRdpFrame : IDisposable
{
    private FrameBufferSlot? _slot;
    private readonly HvRdpRect[] _dirtyRegions;
    private readonly HvRdpFrameMove[] _moveRegions;
    private int _disposed;

    internal HvRdpFrame(
        FrameBufferSlot slot,
        int width,
        int height,
        int stride,
        int byteLength,
        long sequence,
        long baseSequence,
        HvRdpRect damageBounds,
        HvRdpFrameUpdateKind updateKind,
        HvRdpRect[] dirtyRegions,
        HvRdpFrameMove[] moveRegions)
    {
        _slot = slot;
        Width = width;
        Height = height;
        Stride = stride;
        ByteLength = byteLength;
        Sequence = sequence;
        BaseSequence = baseSequence;
        DamageBounds = damageBounds;
        UpdateKind = updateKind;
        _dirtyRegions = dirtyRegions;
        _moveRegions = moveRegions;
    }

    /// <summary>Frame width in pixels.</summary>
    public int Width { get; }
    /// <summary>Frame height in pixels.</summary>
    public int Height { get; }
    /// <summary>Row stride in bytes.</summary>
    public int Stride { get; }
    /// <summary>Total valid byte length of the frame buffer.</summary>
    public int ByteLength { get; }
    /// <summary>Monotonic sequence number of this frame.</summary>
    public long Sequence { get; }
    /// <summary>Sequence number of the prior frame against which <see cref="DirtyRegions"/> were computed.</summary>
    public long BaseSequence { get; }
    /// <summary>Bounding box enclosing all modified regions in this frame.</summary>
    public HvRdpRect DamageBounds { get; }
    /// <summary>Classification of the update relative to <see cref="BaseSequence"/>.</summary>
    public HvRdpFrameUpdateKind UpdateKind { get; }
    /// <summary>Indicates whether the entire desktop should be redrawn.</summary>
    public bool IsFullFrame => UpdateKind == HvRdpFrameUpdateKind.Full;
    /// <summary>Modified desktop rectangles in this update.</summary>
    public ReadOnlySpan<HvRdpRect> DirtyRegions => _dirtyRegions;
    /// <summary>Intra-frame surface copy regions in this update.</summary>
    public ReadOnlySpan<HvRdpFrameMove> MoveRegions => _moveRegions;

    /// <summary>Unmanaged pointer to the top-left BGRA32 pixel.</summary>
    public nint PixelPointer
    {
        get
        {
            var slot = Volatile.Read(ref _slot);
            if (Volatile.Read(ref _disposed) != 0 || slot is null)
                throw new ObjectDisposedException(nameof(HvRdpFrame));
            return (nint)slot.Pixels;
        }
    }

    /// <summary>Read-only span over the unmanaged BGRA32 frame buffer.</summary>
    public ReadOnlySpan<byte> Pixels
    {
        get
        {
            var slot = Volatile.Read(ref _slot);
            if (Volatile.Read(ref _disposed) != 0 || slot is null)
                throw new ObjectDisposedException(nameof(HvRdpFrame));
            return new ReadOnlySpan<byte>(slot.Pixels, ByteLength);
        }
    }

    /// <summary>Creates an independent reference-counted lease over the same immutable pixel buffer.</summary>
    public HvRdpFrame Retain()
    {
        var slot = Volatile.Read(ref _slot);
        if (Volatile.Read(ref _disposed) != 0 || slot is null || !slot.TryRetain())
            throw new ObjectDisposedException(nameof(HvRdpFrame));

        return new HvRdpFrame(
            slot,
            Width,
            Height,
            Stride,
            ByteLength,
            Sequence,
            BaseSequence,
            DamageBounds,
            UpdateKind,
            _dirtyRegions,
            _moveRegions);
    }

    /// <summary>Releases this lease on the underlying unmanaged frame buffer.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        var slot = Interlocked.Exchange(ref _slot, null);
        slot?.Release();
    }
}

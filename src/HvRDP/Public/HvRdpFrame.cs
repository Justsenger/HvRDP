using HvRDP.Memory;

namespace HvRDP;

public readonly record struct HvRdpRect(int Left, int Top, int Right, int Bottom)
{
    public int Width => Right > Left ? Right - Left : 0;
    public int Height => Bottom > Top ? Bottom - Top : 0;
    public bool IsEmpty => Right <= Left || Bottom <= Top;

    public bool IsWithin(int surfaceWidth, int surfaceHeight)
        => surfaceWidth >= 0 && surfaceHeight >= 0 &&
           Left >= 0 && Top >= 0 &&
           Right >= Left && Bottom >= Top &&
           Right <= surfaceWidth && Bottom <= surfaceHeight;

    public bool Contains(HvRdpRect other)
        => !IsEmpty && !other.IsEmpty &&
           Left <= other.Left && Top <= other.Top &&
           Right >= other.Right && Bottom >= other.Bottom;

    public bool Intersects(HvRdpRect other)
        => !IsEmpty && !other.IsEmpty &&
           Left < other.Right && Right > other.Left &&
           Top < other.Bottom && Bottom > other.Top;

    public HvRdpRect Intersect(HvRdpRect other)
    {
        int l = Math.Max(Left, other.Left);
        int t = Math.Max(Top, other.Top);
        int r = Math.Min(Right, other.Right);
        int b = Math.Min(Bottom, other.Bottom);
        return (r > l && b > t) ? new HvRdpRect(l, t, r, b) : default;
    }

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

public readonly record struct HvRdpFrameMove(int SourceX, int SourceY, HvRdpRect Destination);

public enum HvRdpFrameUpdateKind : byte
{
    Unchanged = 0,
    Delta = 1,
    Full = 2,
}

/// <summary>
/// Represents a leased immutable 64-byte-aligned top-down opaque BGRA32 frame.
/// </summary>
/// <remarks>
/// Independent of <see cref="HvRdpSession"/> lifetime: retaining a lease via <see cref="Retain"/>
/// guarantees the underlying unmanaged memory stays valid and immutable even after the session is disposed,
/// until the final lease is disposed.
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

    public int Width { get; }
    public int Height { get; }
    public int Stride { get; }
    public int ByteLength { get; }
    public long Sequence { get; }
    public long BaseSequence { get; }
    public HvRdpRect DamageBounds { get; }
    public HvRdpFrameUpdateKind UpdateKind { get; }
    public bool IsFullFrame => UpdateKind == HvRdpFrameUpdateKind.Full;
    public ReadOnlySpan<HvRdpRect> DirtyRegions => _dirtyRegions;
    public ReadOnlySpan<HvRdpFrameMove> MoveRegions => _moveRegions;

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

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        var slot = Interlocked.Exchange(ref _slot, null);
        slot?.Release();
    }
}

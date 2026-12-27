using HvRDP.Memory;

namespace HvRDP;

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
        HvRdpFrameMove[] moveRegions,
        bool isRefinement = false)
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
        IsRefinement = isRefinement;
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
    /// <summary>
    /// Indicates that this frame only delivers progressive bitplane refinement (<c>RFX_PROGRESSIVE_TILE_UPGRADE</c>)
    /// for previously presented desktop content rather than a new content frame.
    /// </summary>
    public bool IsRefinement { get; }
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
            _moveRegions,
            IsRefinement);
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

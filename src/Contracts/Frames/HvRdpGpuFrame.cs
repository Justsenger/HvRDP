using Microsoft.Win32.SafeHandles;

namespace HvRDP;

/// <summary>
/// Shared Direct3D 11 NT texture handle and keyed-mutex synchronization metadata for a rendered GPU frame.
/// </summary>
public sealed class HvRdpGpuFrame : IDisposable
{
    /// <summary>Initializes a leased GPU texture frame descriptor.</summary>
    public HvRdpGpuFrame(
        long adapterLuid,
        ulong epoch,
        long sequence,
        int slot,
        int width,
        int height,
        SafeFileHandle textureHandle,
        ulong readKey,
        ulong returnKey)
        : this(adapterLuid, epoch, sequence, slot, width, height, textureHandle, readKey, returnKey, isRefinement: false)
    {
    }

    /// <summary>Initializes a leased GPU texture frame descriptor with progressive refinement metadata.</summary>
    public HvRdpGpuFrame(
        long adapterLuid,
        ulong epoch,
        long sequence,
        int slot,
        int width,
        int height,
        SafeFileHandle textureHandle,
        ulong readKey,
        ulong returnKey,
        bool isRefinement)
    {
        AdapterLuid = adapterLuid;
        Epoch = epoch;
        Sequence = sequence;
        Slot = slot;
        Width = width;
        Height = height;
        TextureHandle = textureHandle;
        ReadKey = readKey;
        ReturnKey = returnKey;
        IsRefinement = isRefinement;
    }

    /// <summary>64-bit LUID of the Direct3D 11 adapter owning the shared texture.</summary>
    public long AdapterLuid { get; }
    /// <summary>Monotonic surface pool generation counter incremented across resizes or device resets.</summary>
    public ulong Epoch { get; }
    /// <summary>Monotonic frame sequence number.</summary>
    public long Sequence { get; }
    /// <summary>Index within the shared texture ring (`0..3`).</summary>
    public int Slot { get; }
    /// <summary>Texture width in pixels.</summary>
    public int Width { get; }
    /// <summary>Texture height in pixels.</summary>
    public int Height { get; }
    /// <summary>Duplicated NT handle to the shared BGRA32 Direct3D 11 texture.</summary>
    public SafeFileHandle TextureHandle { get; }
    /// <summary>Keyed-mutex acquisition key required before reading the texture.</summary>
    public ulong ReadKey { get; }
    /// <summary>Keyed-mutex release key used when returning the texture.</summary>
    public ulong ReturnKey { get; }
    /// <summary>
    /// Indicates that this frame only delivers progressive bitplane refinement (<c>RFX_PROGRESSIVE_TILE_UPGRADE</c>)
    /// for previously presented desktop content rather than a new content frame.
    /// </summary>
    public bool IsRefinement { get; }

    /// <summary>Packed 49-bit value encoding <see cref="Slot"/>, <see cref="Width"/>, <see cref="Height"/>, and <see cref="IsRefinement"/> (bit 48).</summary>
    public ulong PackedSlotDims =>
        ((uint)Slot & 0xFFFFUL) |
        (((ulong)(uint)Width & 0xFFFFUL) << 16) |
        (((ulong)(uint)Height & 0xFFFFUL) << 32) |
        (IsRefinement ? (1UL << 48) : 0UL);

    /// <summary>Closes the duplicated NT texture handle.</summary>
    public void Dispose()
    {
        TextureHandle.Dispose();
    }
}

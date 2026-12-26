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

    /// <summary>Packed 48-bit value encoding <see cref="Slot"/>, <see cref="Width"/>, and <see cref="Height"/>.</summary>
    public ulong PackedSlotDims =>
        ((uint)Slot & 0xFFFFUL) |
        (((ulong)(uint)Width & 0xFFFFUL) << 16) |
        (((ulong)(uint)Height & 0xFFFFUL) << 32);

    /// <summary>Closes the duplicated NT texture handle.</summary>
    public void Dispose()
    {
        TextureHandle.Dispose();
    }
}

/// <summary>
/// Consumer interface for pulling shared Direct3D 11 GPU textures or switching back to CPU frame readback.
/// </summary>
public interface IHvRdpGpuFrameReader
{
    /// <summary>Acquires the most recent GPU frame, or <see langword="null"/> if no newer GPU frame is ready.</summary>
    HvRdpGpuFrame? TakeLatest();
    /// <summary>Requests CPU frame readback and returns the sequence threshold from which CPU delivery resumes.</summary>
    ulong RequestCpu();
}

using Microsoft.Win32.SafeHandles;

namespace HvRDP;

public sealed class HvRdpGpuFrame : IDisposable
{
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

    public long AdapterLuid { get; }
    public ulong Epoch { get; }
    public long Sequence { get; }
    public int Slot { get; }
    public int Width { get; }
    public int Height { get; }
    public SafeFileHandle TextureHandle { get; }
    public ulong ReadKey { get; }
    public ulong ReturnKey { get; }

    public ulong PackedSlotDims =>
        ((uint)Slot & 0xFFFFUL) |
        (((ulong)(uint)Width & 0xFFFFUL) << 16) |
        (((ulong)(uint)Height & 0xFFFFUL) << 32);

    public void Dispose()
    {
        TextureHandle.Dispose();
    }
}

public interface IHvRdpGpuFrameReader
{
    HvRdpGpuFrame? TakeLatest();
    ulong RequestCpu();
}

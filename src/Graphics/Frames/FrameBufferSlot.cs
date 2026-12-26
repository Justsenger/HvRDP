using System.Runtime.InteropServices;

namespace HvRDP.Memory;

internal sealed unsafe class FrameBufferSlot
{
    private readonly FrameLeasePool _pool;
    private int _refCount;

    internal FrameBufferSlot(FrameLeasePool pool, int slotIndex)
    {
        _pool = pool;
        SlotIndex = slotIndex;
        _refCount = 1;
        Interlocked.Increment(ref FrameLeasePool.ActiveLeases);
    }

    internal int SlotIndex { get; }
    internal byte* Pixels { get; private set; }
    internal int Capacity { get; private set; }

    internal byte* CursorUnderlay { get; private set; }
    internal int UnderlayCapacity { get; private set; }
    internal int UnderlayX { get; set; }
    internal int UnderlayY { get; set; }
    internal int UnderlayWidth { get; set; }
    internal int UnderlayHeight { get; set; }

    internal ulong ValidPixelSeq { get; set; }
    internal int ValidWidth { get; set; }
    internal int ValidHeight { get; set; }

    internal int RefCount => Volatile.Read(ref _refCount);

    internal bool EnsureCapacity(int requiredBytes)
    {
        if (requiredBytes <= 0 || requiredBytes > HvRdpLimits.MaxFrameBufferBytes)
            return false;
        if (Capacity >= requiredBytes && Pixels != null)
            return true;

        byte* allocated = (byte*)NativeMemory.AlignedAlloc((nuint)requiredBytes, 64);
        if (allocated == null)
            return false;

        NativeMemory.Clear(allocated, (nuint)requiredBytes);
        FrameLeasePool.RecordAlloc(requiredBytes);

        if (Pixels != null)
        {
            NativeMemory.AlignedFree(Pixels);
            FrameLeasePool.RecordFree(Capacity);
        }

        Pixels = allocated;
        Capacity = requiredBytes;
        ValidPixelSeq = 0;
        ValidWidth = 0;
        ValidHeight = 0;
        UnderlayWidth = 0;
        UnderlayHeight = 0;
        return true;
    }

    internal bool EnsureUnderlayCapacity(int requiredBytes)
    {
        if (requiredBytes <= 0)
            return true;
        if (UnderlayCapacity >= requiredBytes && CursorUnderlay != null)
            return true;

        byte* allocated = (byte*)NativeMemory.AlignedAlloc((nuint)requiredBytes, 64);
        if (allocated == null)
            return false;

        FrameLeasePool.RecordAlloc(requiredBytes);
        if (CursorUnderlay != null)
        {
            NativeMemory.AlignedFree(CursorUnderlay);
            FrameLeasePool.RecordFree(UnderlayCapacity);
        }

        CursorUnderlay = allocated;
        UnderlayCapacity = requiredBytes;
        return true;
    }

    internal void ResetRefCountToOne()
    {
        Volatile.Write(ref _refCount, 1);
        Interlocked.Increment(ref FrameLeasePool.ActiveLeases);
    }

    internal bool TryRetain()
    {
        int old = Volatile.Read(ref _refCount);
        while (old > 0 && old < int.MaxValue)
        {
            int actual = Interlocked.CompareExchange(ref _refCount, old + 1, old);
            if (actual == old)
            {
                Interlocked.Increment(ref FrameLeasePool.ActiveLeases);
                return true;
            }
            old = actual;
        }
        return false;
    }

    internal void Release()
    {
        _pool.ReleaseSlot(this, ref _refCount);
    }

    internal void FreeUnmanaged()
    {
        if (Pixels != null)
        {
            NativeMemory.AlignedFree(Pixels);
            FrameLeasePool.RecordFree(Capacity);
            Pixels = null;
            Capacity = 0;
        }
        if (CursorUnderlay != null)
        {
            NativeMemory.AlignedFree(CursorUnderlay);
            FrameLeasePool.RecordFree(UnderlayCapacity);
            CursorUnderlay = null;
            UnderlayCapacity = 0;
        }
    }
}

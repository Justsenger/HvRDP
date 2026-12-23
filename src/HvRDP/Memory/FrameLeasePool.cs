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

/// <summary>
/// 4-slot 64-byte-aligned off-heap frame lease pool.
/// Avoids .NET GC Large Object Heap allocations for 1080p/4K/8K frames and guarantees
/// retained frames remain immutable and valid even after session disposal.
/// </summary>
internal sealed class FrameLeasePool
{
    internal static long ActiveLeases;
    private static long s_activeAllocations;
    private static long s_totalAllocatedBytes;

    private readonly object _gate = new();
    private readonly FrameBufferSlot?[] _slots = new FrameBufferSlot?[HvRdpLimits.FramePoolSlots];
    private readonly AutoResetEvent _slotAvailableEvent = new(false);
    private int _poolReferences = 1;
    private bool _closed;

    internal static long ActiveUnmanagedAllocations => Interlocked.Read(ref s_activeAllocations);
    internal static long TotalAllocatedUnmanagedBytes => Interlocked.Read(ref s_totalAllocatedBytes);

    internal WaitHandle AvailableWaitHandle => _slotAvailableEvent;

    internal static void RecordAlloc(int bytes)
    {
        Interlocked.Increment(ref s_activeAllocations);
        Interlocked.Add(ref s_totalAllocatedBytes, bytes);
    }

    internal static void RecordFree(int bytes)
    {
        Interlocked.Decrement(ref s_activeAllocations);
        Interlocked.Add(ref s_totalAllocatedBytes, -bytes);
    }

    internal FrameBufferSlot? TryTakeSlot()
    {
        lock (_gate)
        {
            if (_closed)
                return null;

            for (int i = 0; i < _slots.Length; i++)
            {
                var existing = _slots[i];
                if (existing is not null && existing.RefCount == 0)
                {
                    existing.ResetRefCountToOne();
                    return existing;
                }
            }

            for (int i = 0; i < _slots.Length; i++)
            {
                if (_slots[i] is null)
                {
                    var created = new FrameBufferSlot(this, i);
                    _slots[i] = created;
                    Interlocked.Increment(ref _poolReferences);
                    return created;
                }
            }

            return null;
        }
    }

    internal void ReleaseSlot(FrameBufferSlot slot, ref int slotRefCount)
    {
        bool destroySlot = false;
        lock (_gate)
        {
            int remaining = Interlocked.Decrement(ref slotRefCount);
            Interlocked.Decrement(ref ActiveLeases);
            if (remaining < 0)
                throw new InvalidOperationException("FrameBufferSlot released more times than retained.");

            if (remaining == 0)
            {
                if (_closed)
                {
                    _slots[slot.SlotIndex] = null;
                    destroySlot = true;
                }
                else
                {
                    SafeSetAvailable();
                }
            }
            else if (remaining == 1 && !_closed)
            {
                SafeSetAvailable();
            }
        }

        if (destroySlot)
        {
            slot.FreeUnmanaged();
            DecrementPoolReference();
        }
    }

    internal void Close()
    {
        Span<FrameBufferSlot?> toFree = [null, null, null, null];
        int freeCount = 0;
        lock (_gate)
        {
            if (_closed)
                return;
            _closed = true;

            for (int i = 0; i < _slots.Length; i++)
            {
                var slot = _slots[i];
                if (slot is not null && slot.RefCount == 0)
                {
                    toFree[freeCount++] = slot;
                    _slots[i] = null;
                }
            }
        }

        for (int i = 0; i < freeCount; i++)
        {
            toFree[i]!.FreeUnmanaged();
            DecrementPoolReference();
        }

        DecrementPoolReference();
    }

    private void SafeSetAvailable()
    {
        try
        {
            _slotAvailableEvent.Set();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void DecrementPoolReference()
    {
        if (Interlocked.Decrement(ref _poolReferences) == 0)
        {
            _slotAvailableEvent.Dispose();
        }
    }
}

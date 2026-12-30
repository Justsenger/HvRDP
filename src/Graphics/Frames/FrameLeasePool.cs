namespace HvRDP.Memory;

/// <summary>
/// 4-slot 64-byte-aligned off-heap frame lease pool.
/// Avoids .NET GC Large Object Heap allocations for 1080p/4K/8K frames and guarantees
/// retained frames remain immutable and valid even after session disposal.
/// </summary>
internal sealed class FrameLeasePool(Action? onSlotAvailable = null)
{
    internal static long ActiveLeases;
    private static long s_activeAllocations;
    private static long s_totalAllocatedBytes;

    private readonly object _gate = new();
    private readonly FrameBufferSlot?[] _slots = new FrameBufferSlot?[HvRdpLimits.FramePoolSlots];
    private readonly Action? _onSlotAvailable = onSlotAvailable;
    private AutoResetEvent? _slotAvailableEvent;
    private int _poolReferences = 1;
    private bool _closed;
    private bool _waitingForSlot;

    internal static long ActiveUnmanagedAllocations => Interlocked.Read(ref s_activeAllocations);
    internal static long TotalAllocatedUnmanagedBytes => Interlocked.Read(ref s_totalAllocatedBytes);

    internal WaitHandle AvailableWaitHandle =>
        LazyInitializer.EnsureInitialized(ref _slotAvailableEvent, static () => new AutoResetEvent(false));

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

    internal FrameBufferSlot? TryTakeSlot(FrameBufferSlot? front = null)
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

            // A retained front may have become exclusive between the compositor's
            // check and taking this lock. In that case arrange an immediate retry.
            if (front?.RefCount != 1)
            {
                _waitingForSlot = true;
                return null;
            }
        }
        _onSlotAvailable?.Invoke();
        return null;
    }

    internal void ReleaseSlot(FrameBufferSlot slot, ref int slotRefCount)
    {
        bool destroySlot = false;
        bool notifyAvailable = false;
        lock (_gate)
        {
            int remaining = Interlocked.Decrement(ref slotRefCount);
            Interlocked.Decrement(ref ActiveLeases);
            if (remaining < 0)
                throw new InvalidOperationException("FrameBufferSlot released more times than retained.");

            if (remaining == 0 && _closed)
            {
                _slots[slot.SlotIndex] = null;
                destroySlot = true;
            }
            else if (remaining <= 1 && !_closed && _waitingForSlot)
            {
                if (_slotAvailableEvent is not null) SafeSetAvailable();
                notifyAvailable = true;
                _waitingForSlot = false;
            }
        }

        if (notifyAvailable)
            _onSlotAvailable?.Invoke();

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
            Volatile.Read(ref _slotAvailableEvent)?.Set();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void DecrementPoolReference()
    {
        if (Interlocked.Decrement(ref _poolReferences) == 0)
        {
            Interlocked.Exchange(ref _slotAvailableEvent, null)?.Dispose();
        }
    }
}

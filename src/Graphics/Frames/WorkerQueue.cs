namespace HvRDP.Memory;

// Single consumer. Closing rejects new work and drains already accepted callbacks.
// No semaphore spin phase on the empty-queue path.
internal sealed class WorkerQueue(int capacity = int.MaxValue)
{
    private readonly Queue<Action> _items = new();
    private bool _closed;
    private int _blockedProducers;

    public bool TryAdd(Action action)
    {
        lock (_items)
        {
            while (!_closed && _items.Count == capacity)
            {
                _blockedProducers++;
                try { Monitor.Wait(_items); }
                finally { _blockedProducers--; }
            }
            if (_closed) return false;
            _items.Enqueue(action);
            if (_items.Count == 1) Monitor.Pulse(_items);
            return true;
        }
    }

    public void Add(Action action)
    {
        if (!TryAdd(action)) throw new ObjectDisposedException(nameof(WorkerQueue));
    }

    public void Drain()
    {
        while (true)
        {
            Action action;
            lock (_items)
            {
                while (!_closed && _items.Count == 0)
                    Monitor.Wait(_items);
                if (_items.Count == 0) return;
                action = _items.Dequeue();
                if (_blockedProducers > 0) Monitor.PulseAll(_items);
            }
            action();
        }
    }

    public void Complete()
    {
        lock (_items)
        {
            if (_closed) return;
            _closed = true;
            Monitor.PulseAll(_items);
        }
    }
}

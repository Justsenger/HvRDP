using System.Threading.Tasks.Sources;
using static HvRDP.Protocol.InputRules;

namespace HvRDP.Memory;

/// <summary>
/// Bounded 256-slot outbound input &amp; control queue with pure mouse-move coalescing,
/// engine-level scan-code normalization, and shrink-resize button-UP protection.
/// Key press/release and mouse button clicks are never dropped or overwritten by mouse moves.
/// </summary>
internal sealed class OutboundQueue : IDisposable, IValueTaskSource<bool>
{
    private const int MaxQueuedBytes = 32 * 1024 * 1024;
    private readonly object _gate = new();
    private readonly OutboundItem[] _ring = new OutboundItem[HvRdpLimits.InputQueueCapacity];
    // Exactly one outbound loop owns the read side. Producers complete its reusable
    // wait under the ring lock, but never execute the consumer on a producer thread.
    // When ContinuationDispatcher is bound (e.g. dedicated write I/O thread), wakeups
    // bypass the shared ThreadPool; otherwise they fall back to ThreadPool queueing.
    private ManualResetValueTaskSourceCore<bool> _signal = new() { RunContinuationsAsynchronously = false };
    private readonly Action _runPendingContinuation;
    private static readonly WaitCallback ThreadPoolCallback = static s => ((OutboundQueue)s!).RunPendingContinuation();
    private Action<object?>? _pendingContinuation;
    private object? _pendingState;
    internal Func<Action, bool>? ContinuationDispatcher { get; set; }
    private CancellationTokenRegistration _registration;
    private bool _reading, _waiting;
    internal int PendingWakeups { get { lock (_gate) return _reading && !_waiting ? 1 : 0; } }
    private int _head;
    private int _count;
    private int _queuedPayloadBytes;
    private bool _drainRequested;
    private bool _closed;

    public OutboundQueue()
    {
        _runPendingContinuation = RunPendingContinuation;
    }

    public int Count
    {
        get { lock (_gate) return _count; }
    }

    public bool TryEnqueueScanCode(ushort scanCode, bool extended, bool down)
    {
        if (scanCode is 0 or > 255)
            return false;
        NormalizeScanCode(scanCode, ref extended);

        return TryEnqueue(new OutboundCommand
        {
            Kind = OutboundCommandKind.ScanCode,
            Code = scanCode,
            Extended = extended,
            Down = down,
        });
    }

    public bool TryEnqueueScanCodes(ReadOnlySpan<HvRdpKeyEvent> events)
    {
        if (events.IsEmpty || events.Length > 128)
            return false;
        for (int i = 0; i < events.Length; i++)
        {
            if (events[i].ScanCode is 0 or > 255)
                return false;
        }

        lock (_gate)
        {
            if (_closed || _count + events.Length > HvRdpLimits.InputQueueCapacity)
                return false;

            for (int i = 0; i < events.Length; i++)
            {
                var ev = events[i];
                bool ext = ev.Extended;
                NormalizeScanCode(ev.ScanCode, ref ext);
                int idx = (_head + _count) % HvRdpLimits.InputQueueCapacity;
                _ring[idx] = new OutboundCommand
                {
                    Kind = OutboundCommandKind.ScanCode,
                    Code = ev.ScanCode,
                    Extended = ext,
                    Down = ev.Down,
                };
                _count++;
            }
            WakeReaderLocked();
        }
        return true;
    }

    public bool TryEnqueueAbsolutePointer(
        ushort x,
        ushort y,
        HvRdpPointerButton button,
        bool down,
        short wheel,
        int desktopWidth,
        int desktopHeight,
        short horizontalWheel = 0)
    {
        if (!ValidateAndClampPointer(ref x, ref y, button, down, wheel, desktopWidth, desktopHeight, horizontalWheel))
            return false;

        return TryEnqueue(new OutboundCommand
        {
            Kind = OutboundCommandKind.AbsolutePointer,
            X = x,
            Y = y,
            Button = button,
            Down = down,
            Wheel = wheel,
            HorizontalWheel = horizontalWheel,
        });
    }

    public bool TryEnqueueRelativePointer(
        short dx,
        short dy,
        HvRdpPointerButton button,
        bool down,
        short wheel,
        int desktopWidth,
        int desktopHeight,
        short horizontalWheel = 0)
    {
        if (!ValidateRelativePointer(button, down, wheel, desktopWidth, desktopHeight, horizontalWheel))
            return false;

        return TryEnqueue(new OutboundCommand
        {
            Kind = OutboundCommandKind.RelativePointer,
            DeltaX = dx,
            DeltaY = dy,
            Button = button,
            Down = down,
            Wheel = wheel,
            HorizontalWheel = horizontalWheel,
        });
    }

    public bool TryEnqueue(in OutboundItem command)
    {
        int payloadLen = command.Payload?.Length ?? command.InlineLength;

        lock (_gate)
        {
            if (_closed)
                return false;

            if (_count > 0)
            {
                int tailIdx = (_head + _count - 1) % HvRdpLimits.InputQueueCapacity;
                ref var tail = ref _ring[tailIdx].Input;
                if (command.Input.IsPureAbsoluteMove && tail.IsPureAbsoluteMove)
                {
                    tail.X = command.Input.X;
                    tail.Y = command.Input.Y;
                    return true;
                }
                if (command.Input.IsPureRelativeMove && tail.IsPureRelativeMove)
                {
                    tail.DeltaX = (short)Math.Clamp(tail.DeltaX + command.Input.DeltaX, short.MinValue, short.MaxValue);
                    tail.DeltaY = (short)Math.Clamp(tail.DeltaY + command.Input.DeltaY, short.MinValue, short.MaxValue);
                    return true;
                }
            }

            if (_count >= HvRdpLimits.InputQueueCapacity)
                return false;
            if (payloadLen > MaxQueuedBytes - _queuedPayloadBytes)
                return false;

            int idx = (_head + _count) % HvRdpLimits.InputQueueCapacity;
            _ring[idx] = command;
            _count++;
            _queuedPayloadBytes += payloadLen;
            WakeReaderLocked();
        }
        return true;
    }

    public bool TryDequeue(out OutboundItem command)
    {
        lock (_gate)
        {
            if (_count == 0)
            {
                command = default;
                return false;
            }

            command = _ring[_head];
            _ring[_head] = default;
            _head = (_head + 1) % HvRdpLimits.InputQueueCapacity;
            _count--;
            _queuedPayloadBytes -= command.Payload?.Length ?? command.InlineLength;
            return true;
        }
    }

    internal bool RequestDrainAndRelease()
    {
        lock (_gate)
        {
            if (_closed) return false;
            _drainRequested = true;
            WakeReaderLocked();
            return true;
        }
    }

    internal bool TryConsumeDrainRequest()
    {
        lock (_gate)
        {
            if (!_drainRequested || _count != 0) return false;
            _drainRequested = false;
            return true;
        }
    }

    public ValueTask<bool> WaitToReadAsync(CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (_reading) throw new InvalidOperationException("Only one outbound reader is supported.");
            if (_count != 0 || _drainRequested) return new(true);
            if (_closed) return new(false);
            if (cancellationToken.IsCancellationRequested) return ValueTask.FromCanceled<bool>(cancellationToken);
            _signal.Reset();
            _reading = _waiting = true;
            _registration = cancellationToken.UnsafeRegister(static (state, token) =>
                ((OutboundQueue)state!).CancelRead(token), this);
            return new(this, _signal.Version);
        }
    }

    private void WakeReaderLocked()
    {
        if (!_waiting) return;
        _waiting = false;
        _signal.SetResult(!_closed);
    }

    private void CancelRead(CancellationToken token)
    {
        lock (_gate)
        {
            if (!_waiting) return;
            _waiting = false;
            _signal.SetException(new OperationCanceledException(token));
        }
    }

    bool IValueTaskSource<bool>.GetResult(short token)
    {
        // Join a racing cancellation callback before reusing the source for a new wait.
        _registration.Dispose();
        lock (_gate)
        {
            try { return _signal.GetResult(token); }
            finally { _reading = false; }
        }
    }

    ValueTaskSourceStatus IValueTaskSource<bool>.GetStatus(short token) => _signal.GetStatus(token);

    void IValueTaskSource<bool>.OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
    {
        _pendingContinuation = continuation;
        _pendingState = state;
        _signal.OnCompleted(
            static boxed => ((OutboundQueue)boxed!).DispatchContinuation(),
            this,
            token,
            flags & ~ValueTaskSourceOnCompletedFlags.UseSchedulingContext);
    }

    private void DispatchContinuation()
    {
        if (ContinuationDispatcher is { } dispatch && dispatch(_runPendingContinuation))
            return;
        ThreadPool.UnsafeQueueUserWorkItem(ThreadPoolCallback, this);
    }

    private void RunPendingContinuation()
    {
        Action<object?>? cb = _pendingContinuation;
        object? st = _pendingState;
        _pendingContinuation = null;
        _pendingState = null;
        cb?.Invoke(st);
    }

    // Called only after the old writer has stopped. Even a reused MCS ID may
    // refer to a different channel after reconnect. Only the display intent survives.
    public (int Width, int Height, uint Scale)? ResetForReconnect()
    {
        lock (_gate)
        {
            (int, int, uint)? latest = null;
            for (int i = _count - 1; i >= 0; i--)
            {
                ref var cmd = ref _ring[(_head + i) % _ring.Length];
                if (cmd.Kind == OutboundItem.Operation.DisplayResize)
                {
                    latest = (cmd.Width, cmd.Height, cmd.Scale);
                    break;
                }
            }
            ClearLocked();
            return latest;
        }
    }

    private void ClearLocked()
    {
        Array.Clear(_ring);
        _head = _count = _queuedPayloadBytes = 0;
        _drainRequested = false;
    }

    public void Close()
    {
        lock (_gate)
        {
            if (_closed)
                return;
            _closed = true;
            ClearLocked();
            WakeReaderLocked();
            _registration.Unregister();
        }
    }

    public void Dispose() => Close();
}

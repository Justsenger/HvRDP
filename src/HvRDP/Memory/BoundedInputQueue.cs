namespace HvRDP.Memory;

internal enum OutboundCommandKind : byte
{
    ScanCode = 1,
    AbsolutePointer = 2,
    DisplayResize = 3,
    ClipboardPayload = 4,
    KeyboardSync = 5,
    PauseKey = 6,
    AudioInputPcm = 7,
    UnicodeKey = 9,
    RelativePointer = 10,
    RawChannelWrite = 20,
    GfxFrameAck = 21,
    ChangeQuality,
    ReleasePointers,
}

internal struct OutboundCommand
{
    public OutboundCommandKind Kind;
    public ushort Code;
    public ushort X;
    public ushort Y;
    public short DeltaX;
    public short DeltaY;
    public short Wheel;
    public short HorizontalWheel;
    public HvRdpPointerButton Button;
    public bool Extended;
    public bool Down;
    public uint AuxA;
    public uint AuxB;
    public ushort ChannelId;
    public Channels.RdpgfxChannel.QualityTimer? QualityTimer;
    public byte[]? Payload;

    public readonly bool IsPureAbsoluteMove =>
        Kind == OutboundCommandKind.AbsolutePointer &&
        Button == HvRdpPointerButton.None &&
        Wheel == 0 && HorizontalWheel == 0;

    public readonly bool IsPureRelativeMove =>
        Kind == OutboundCommandKind.RelativePointer &&
        Button == HvRdpPointerButton.None &&
        Wheel == 0 && HorizontalWheel == 0;
}

/// <summary>
/// Bounded 256-slot outbound input &amp; control queue with pure mouse-move coalescing,
/// engine-level scan-code normalization (Bug #3), and shrink-resize button-UP protection (Bug #9).
/// Key press/release and mouse button clicks are never dropped or overwritten by mouse moves.
/// </summary>
internal sealed class BoundedInputQueue : IDisposable
{
    private readonly object _gate = new();
    private readonly OutboundCommand[] _ring = new OutboundCommand[HvRdpLimits.InputQueueCapacity];
    private readonly SemaphoreSlim _signal = new(0, 1);
    internal int PendingWakeups => _signal.CurrentCount;
    private int _head;
    private int _count;
    private int _queuedPayloadBytes;
    private bool _closed;

    public int Count
    {
        get { lock (_gate) return _count; }
    }

    /// <summary>
    /// Normalizes PC AT scan codes before transmission (Bug #3 fix):
    /// Right Shift (<c>0x36</c>) and NumLock (<c>0x45</c>) MUST NOT set <c>KBDFLAGS_EXTENDED</c>,
    /// because Windows guests ignore <c>0xE036</c> and <c>0xE045</c>.
    /// </summary>
    public static void NormalizeScanCode(ushort scanCode, ref bool extended)
    {
        if (scanCode is 0x36 or 0x45)
            extended = false;
    }

    public static bool ValidateAndClampPointer(
        ref ushort x,
        ref ushort y,
        HvRdpPointerButton button,
        bool down,
        short wheel,
        int desktopWidth,
        int desktopHeight,
        short horizontalWheel = 0)
    {
        if (!ValidateRelativePointer(button, down, wheel, desktopWidth, desktopHeight, horizontalWheel))
            return false;

        bool isButtonRelease = button != HvRdpPointerButton.None && !down;
        if (!isButtonRelease && (x >= desktopWidth || y >= desktopHeight))
            return false;

        // Bug #9 fix: button-UP releases outside current dimensions after a window shrink are allowed and clamped.
        if (x >= desktopWidth)
            x = (ushort)(desktopWidth - 1);
        if (y >= desktopHeight)
            y = (ushort)(desktopHeight - 1);
        return true;
    }

    public static bool ValidateRelativePointer(
        HvRdpPointerButton button,
        bool down,
        short wheel,
        int desktopWidth,
        int desktopHeight,
        short horizontalWheel = 0)
    {
        if (desktopWidth <= 0 || desktopHeight <= 0)
            return false;
        if (button is not (HvRdpPointerButton.None or HvRdpPointerButton.Left or HvRdpPointerButton.Right or HvRdpPointerButton.Middle
            or HvRdpPointerButton.XButton1 or HvRdpPointerButton.XButton2))
            return false;
        if (wheel is < -255 or > 255 || horizontalWheel is < -255 or > 255 || (wheel != 0 && horizontalWheel != 0))
            return false;
        if ((wheel != 0 || horizontalWheel != 0) && button != HvRdpPointerButton.None)
            return false;
        if (down && button == HvRdpPointerButton.None)
            return false;
        return true;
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
            if (_count == events.Length && _signal.CurrentCount == 0) _signal.Release();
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

    public bool TryEnqueue(in OutboundCommand command)
    {
        int payloadLen = command.Payload?.Length ?? 0;

        lock (_gate)
        {
            if (_closed)
                return false;

            if (_count > 0)
            {
                int tailIdx = (_head + _count - 1) % HvRdpLimits.InputQueueCapacity;
                ref var tail = ref _ring[tailIdx];
                if (command.IsPureAbsoluteMove && tail.IsPureAbsoluteMove)
                {
                    tail.X = command.X;
                    tail.Y = command.Y;
                    return true;
                }
                if (command.IsPureRelativeMove && tail.IsPureRelativeMove)
                {
                    tail.DeltaX = (short)Math.Clamp(tail.DeltaX + command.DeltaX, short.MinValue, short.MaxValue);
                    tail.DeltaY = (short)Math.Clamp(tail.DeltaY + command.DeltaY, short.MinValue, short.MaxValue);
                    return true;
                }
            }

            if (_count >= HvRdpLimits.InputQueueCapacity)
                return false;
            if (payloadLen > HvRdpLimits.MaxClipboardSnapshotBytes - _queuedPayloadBytes)
                return false;

            int idx = (_head + _count) % HvRdpLimits.InputQueueCapacity;
            _ring[idx] = command;
            _count++;
            _queuedPayloadBytes += payloadLen;
            if (_count == 1 && _signal.CurrentCount == 0) _signal.Release();
        }
        return true;
    }

    public bool TryDequeue(out OutboundCommand command)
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
            if (_count == 0) _signal.Wait(0);
            if (command.Payload is not null)
                _queuedPayloadBytes -= command.Payload.Length;
            return true;
        }
    }

    public async ValueTask<bool> WaitToReadAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            lock (_gate)
            {
                if (_count > 0)
                    return true;
                if (_closed)
                    return false;
            }

            await _signal.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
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
                if (cmd.Kind == OutboundCommandKind.DisplayResize)
                {
                    latest = ((int)(cmd.AuxA & 0xffff), (int)(cmd.AuxA >> 16), cmd.AuxB);
                    break;
                }
            }
            ClearLocked();
            while (_signal.Wait(0)) { }
            return latest;
        }
    }

    private void ClearLocked()
    {
        Array.Clear(_ring);
        _head = _count = _queuedPayloadBytes = 0;
    }

    public void Close()
    {
        lock (_gate)
        {
            if (_closed)
                return;
            _closed = true;
            ClearLocked();
            if (_signal.CurrentCount == 0) _signal.Release();
        }
    }

    public void Dispose()
    {
        Close();
        _signal.Dispose();
    }
}

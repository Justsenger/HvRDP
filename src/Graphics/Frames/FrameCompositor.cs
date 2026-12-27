namespace HvRDP.Memory;

internal sealed unsafe partial class FrameCompositor : IDisposable
{
    private const int DirtyHistoryMax = 128;

    private readonly record struct DirtyHistoryEntry(ulong PixelSeq, HvRdpRect Rect);
    private sealed record CursorImage(int Width, int Height, int HotX, int HotY, byte[] Pixels);

    private readonly object _captureGate = new();
    private readonly object _frontGate = new();
    private readonly object _cursorGate = new();
    private readonly FrameLeasePool _pool;

    private FrameBufferSlot? _pending;
    private FrameBufferSlot? _front;
    private HvRdpFrame? _frontFrame;
    private long _lastDispatchedSequence = -1;

    private bool _pendingReady;
    private bool _pendingFull;
    private bool _pendingHasNewContent;
    private bool _hasBase;
    private int _pendingWidth;
    private int _pendingHeight;
    private int _baseWidth;
    private int _baseHeight;
    private HvRdpRect _pendingBounds;
    private readonly List<HvRdpRect> _pendingRects = new(32);

    private readonly DirtyHistoryEntry[] _history = new DirtyHistoryEntry[DirtyHistoryMax];
    private int _historyHead;
    private int _historyCount;
    private ulong _pixelSeq;
    private ulong _historyMinValidSeq;
    private long _sequence;

    private CursorImage? _cursor;
    private bool _cursorShapeInitialized;
    private bool _cursorEmitPending;
    private int _cursorX;
    private int _cursorY;
    private ulong _cursorRevision;
    private ulong _renderedCursorRevision;
    private int _nativeCursorMode;
    private bool _disposed;
    private bool _surfaceFrameOpen;

    internal void SetSurfaceFrameOpen(bool open)
    {
        lock (_frontGate) _surfaceFrameOpen = open;
    }

    public FrameCompositor(bool initialNativeCursorMode = true, Action? onSlotAvailable = null)
    {
        _pool = new FrameLeasePool(onSlotAvailable);
        _nativeCursorMode = initialNativeCursorMode ? 1 : 0;
        _pending = _pool.TryTakeSlot() ?? throw new OutOfMemoryException("Failed to initialize pending frame slot.");
    }

    public WaitHandle SlotAvailableWaitHandle => _pool.AvailableWaitHandle;

    public bool NativeCursorMode
    {
        get => Volatile.Read(ref _nativeCursorMode) != 0;
        set
        {
            int next = value ? 1 : 0;
            lock (_cursorGate)
            {
                int prev = Interlocked.Exchange(ref _nativeCursorMode, next);
                if (next != 0)
                    _cursorEmitPending = true;
                if (prev != next)
                    _cursorRevision++;
            }
        }
    }

    public bool SetCursorShape(ReadOnlySpan<byte> bgraPixels, int width, int height, int hotX, int hotY, out bool changed)
    {
        changed = false;
        CursorImage? newCursor = null;
        if (!bgraPixels.IsEmpty)
        {
            if (width <= 0 || height <= 0 || width > HvRdpLimits.MaxCursorDimension || height > HvRdpLimits.MaxCursorDimension)
                return false;
            if (hotX < 0 || hotY < 0 || hotX >= width || hotY >= height)
                return false;
            if (bgraPixels.Length != width * height * 4)
                return false;

            if (!HvRdpCursorUpdate.IsFullyTransparent(bgraPixels))
                newCursor = new CursorImage(width, height, hotX, hotY, bgraPixels.ToArray());
        }

        lock (_cursorGate)
        {
            bool unchanged = newCursor is not null
                ? (_cursor is not null &&
                   _cursor.Width == newCursor.Width &&
                   _cursor.Height == newCursor.Height &&
                   _cursor.HotX == newCursor.HotX &&
                   _cursor.HotY == newCursor.HotY &&
                   _cursor.Pixels.AsSpan().SequenceEqual(newCursor.Pixels))
                : (_cursor is null && _cursorShapeInitialized);

            if (unchanged)
                return true;

            _cursor = newCursor;
            _cursorShapeInitialized = true;
            _cursorRevision++;
            _cursorEmitPending = true;
            changed = true;
            return true;
        }
    }

    public bool SetCursorPosition(int x, int y)
    {
        if (x < 0 || y < 0)
            return false;

        bool nativeMode = NativeCursorMode;
        bool softwareChanged = false;
        lock (_cursorGate)
        {
            if (_cursorX != x || _cursorY != y)
            {
                _cursorX = x;
                _cursorY = y;
                if (!nativeMode)
                {
                    _cursorRevision++;
                    softwareChanged = true;
                }
            }
        }
        return softwareChanged;
    }

    public bool TryPopPendingNativeCursor(out HvRdpCursorUpdate? update)
    {
        update = null;
        lock (_cursorGate)
        {
            if (!_cursorEmitPending || Volatile.Read(ref _nativeCursorMode) == 0)
                return false;

            _cursorEmitPending = false;
            if (_cursor is null)
            {
                update = HvRdpCursorUpdate.Hidden;
            }
            else
            {
                byte[] copy = (byte[])_cursor.Pixels.Clone();
                update = new HvRdpCursorUpdate(_cursor.Width, _cursor.Height, _cursor.HotX, _cursor.HotY, copy);
            }
            return true;
        }
    }

    /// <summary>
    /// Produces the next immutable <see cref="HvRdpFrame"/> with one active caller lease, or null if no frame/cursor update is ready.
    /// </summary>
    public HvRdpFrame? ProduceNextFrame()
    {
        lock (_frontGate)
        {
            if (_disposed)
                return null;

            _ = ProduceNextFrameUnderFrontGate(retainForCaller: false);
            if (_frontFrame is null || _lastDispatchedSequence == _frontFrame.Sequence)
                return null;
            _lastDispatchedSequence = _frontFrame.Sequence;
            return _frontFrame.Retain();
        }
    }

    /// <summary>
    /// Advances pending pixels into the front slot without returning an extra caller lease.
    /// </summary>
    public bool PromotePendingToFront()
    {
        lock (_frontGate)
        {
            if (_disposed)
                return false;

            return ProduceNextFrameUnderFrontGate(retainForCaller: false) is not null;
        }
    }

    /// <summary>
    /// Captures the latest complete front frame with an independent lease without copying pixels.
    /// </summary>
    public HvRdpFrame? CaptureLatestFrame()
    {
        lock (_frontGate)
        {
            if (_disposed)
                return null;

            // If pending updates haven't been promoted yet, promote them first so CaptureFrame sees latest pixels.
            _ = ProduceNextFrameUnderFrontGate(retainForCaller: false);
            return _frontFrame?.Retain();
        }
    }

    // Keep allocation leases and the public frame sequence across a transport change.
    internal void ResetConnection()
    {
        lock (_frontGate)
        {
            lock (_captureGate)
            {
                _frontFrame = null;
                _surfaceFrameOpen = false;
                _pendingReady = _pendingFull = _pendingHasNewContent = _hasBase = false;
                _pendingRects.Clear();
                _historyHead = _historyCount = 0;
                _historyMinValidSeq = _pixelSeq;
            }
            lock (_cursorGate)
            {
                _cursor = null;
                _cursorX = _cursorY = 0;
                _cursorShapeInitialized = _cursorEmitPending = false;
                _renderedCursorRevision = _cursorRevision;
            }
        }
    }

    public void Dispose()
    {
        FrameBufferSlot? pending;
        FrameBufferSlot? front;
        lock (_frontGate)
        {
            lock (_captureGate)
            {
                if (_disposed)
                    return;
                _disposed = true;
                pending = _pending;
                _pending = null;
                front = _front;
                _front = null;
                _frontFrame = null;
            }
        }

        pending?.Release();
        front?.Release();
        _pool.Close();
    }
}

using HvRDP.Channels;
using HvRDP.Graphics;

namespace HvRDP;

internal sealed partial class SessionRuntime
{
    internal async Task RunDispatcherLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            int waitMs = await Graphics.PollAsync().ConfigureAwait(false);
            long started = Environment.TickCount64;
            waitMs = DispatcherDelay(waitMs);
            DrainPendingCallbacksOutsideLocks();
            // Subscribers may take time. Keep the deadline computed by this poll.
            if (waitMs >= 0)
                waitMs = (int)Math.Max(0, waitMs - (Environment.TickCount64 - started));
            _ = await _dispatcherSignal.WaitAsync(waitMs, cancellationToken).ConfigureAwait(false);
        }
    }

    private int DispatcherDelay(int waitMs)
    {
        ulong nowTickMs = (ulong)Environment.TickCount64;
        waitMs = MinTimeout(waitMs, _dispChannel?.GetWaitTimeoutMs(nowTickMs) ?? Timeout.Infinite);
        waitMs = MinTimeout(waitMs, _cliprdrChannel?.CheckTimeoutsAndGetWaitMs(nowTickMs) ?? Timeout.Infinite);
        return waitMs;

        static int MinTimeout(int a, int b)
        {
            if (a == Timeout.Infinite)
                return b;
            if (b == Timeout.Infinite)
                return a;
            return Math.Min(a, b);
        }
    }

    private void DrainPendingCallbacksOutsideLocks()
    {
        while (_compositor.TryPopPendingNativeCursor(out HvRdpCursorUpdate? cursorUpdate) && cursorUpdate is not null)
        {
            OnCursorChangedInternal(cursorUpdate);
        }

        while (true)
        {
            using HvRdpFrame? frame = _compositor.ProduceNextFrame();
            if (frame is null)
                break;

            _options.PacketTap?.OnFrameCommitted(frame.Sequence, frame.Width, frame.Height, frame.Pixels);
            DeliverFrameToSubscribers(frame);
        }

        DrainChannelEventsOutsideLocks();

        if (Volatile.Read(ref _run.LoginPending) != 0)
        {
            OnLoginCompletedInternal();
            if (Interlocked.Exchange(ref _run.LoginPending, 0) == 2)
                _dispChannel?.OnDesktopFrame();
        }
    }

    private void DrainChannelEventsOutsideLocks()
    {
        DrainGfxCapsEventsOutsideLocks();
        _dispChannel?.DrainPendingEventsOutsideLocks();
        _cliprdrChannel?.DrainPendingEventsOutsideLocks();
        _rdpsndChannel?.DrainPendingEventsOutsideLocks();
        _audinChannel?.DrainPendingEventsOutsideLocks();
    }

    private void DrainGfxCapsEventsOutsideLocks()
    {
        while (true)
        {
            (uint Version, bool IsConfirm) item;
            lock (_run.CapsEvents)
            {
                if (_run.CapsEvents.Count == 0)
                    break;
                item = _run.CapsEvents.Dequeue();
            }

            bool localScale = _options.EnhancedMode && item.Version == RdpgfxCapVersions.V81;
            if (localScale != _lastDispatchedLocalDesktopScale)
            {
                _lastDispatchedLocalDesktopScale = localScale;
                EventDispatch.Raise(DesktopScaleModeChanged);
            }

            if (item.IsConfirm)
                EventDispatch.Raise(GfxCapsConfirmed, item.Version);
        }
    }
}

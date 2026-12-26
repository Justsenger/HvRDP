using HvRDP.Channels;
using HvRDP.Graphics;
using HvRDP.Memory;
using HvRDP.Protocol;
using HvRDP.Transport;

namespace HvRDP;

internal sealed partial class SessionRuntime : IAsyncDisposable
{
    internal async Task RunDispatcherLoopAsync(CancellationToken cancellationToken)
    {
        // The final pending frame may be the only work left when a retained lease is returned.
        var slotWake = ThreadPool.RegisterWaitForSingleObject(_compositor.SlotAvailableWaitHandle,
            static (state, _) => ((SessionRuntime)state!).SignalDispatcher(), this, Timeout.Infinite, false);
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                int waitMs = await DispatcherDelayAsync().ConfigureAwait(false);
                _ = await _dispatcherSignal.WaitAsync(waitMs, cancellationToken).ConfigureAwait(false);
                _ = await DispatcherDelayAsync().ConfigureAwait(false);
                DrainPendingCallbacksOutsideLocks();
            }
        }
        finally { slotWake.Unregister(null); }
    }

    private async ValueTask<int> DispatcherDelayAsync()
    {
        // Use one snapshot. A newly published pipeline must not accidentally be
        // polled on this thread between the hardware check and the resize gate.
        var gfx = CurrentGraphics;
        int waitMs = gfx is { IsHardwareD3D11: true }
            ? await GetGraphicsWorker().InvokeAsync(gfx.PollDispatcher).ConfigureAwait(false)
            : gfx?.GetResizeGateWaitTimeoutMs((ulong)Environment.TickCount64) ?? Timeout.Infinite;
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

        if (Interlocked.Exchange(ref _run.LoginPending, 0) != 0)
        {
            OnLoginCompletedInternal();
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

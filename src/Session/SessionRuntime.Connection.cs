using HvRDP.Channels;
using HvRDP.Graphics;
using HvRDP.Memory;
using HvRDP.Protocol;
using HvRDP.Transport;

namespace HvRDP;

internal sealed partial class SessionRuntime : IAsyncDisposable
{
    internal InboundRouter CreateRouter() => new(_run, GraphicsReceiver, SignalDispatcher);

    private async Task<bool> RunConnectionAsync(CancellationToken token, Func<(Stream Read, Stream Write)>? testStreams)
    {
        var run = _run;
        lock (_qualityGate) run.Quality = QualityMode;
        var streams = testStreams?.Invoke();
        run.Open(streams);
        try
        {
            BindChannels(run);
            var router = CreateRouter();
            var info = await RdpHandshake.ActivateAsync(run, router, new FastPathUpdateBridge(this),
                streams is null, token).ConfigureAwait(false);
            OnConnectedInternal(info);
            return await RunActiveConnectionAsync(run, router).ConfigureAwait(false);
        }
        finally
        {
            // Channel close releases surface decoders on the same worker that consumed the last PDU.
            if (CurrentGraphics is { IsHardwareD3D11: true }) await GetGraphicsWorker();
            run.CloseChannels();
        }
    }

    private async Task<bool> RunActiveConnectionAsync(ConnectionRun run, InboundRouter router)
    {
        SignalDispatcher();
        var inboundTask = router.ReceiveAsync(new FastPathUpdateBridge(this));
        var outboundTask = RunOutboundLoopAsync(run);
        var dispatcherTask = RunDispatcherLoopAsync(run.Lifetime.Token);

        Task completed = await Task.WhenAny(inboundTask, outboundTask, dispatcherTask).ConfigureAwait(false);
        run.Lifetime.Cancel();
        SignalSessionStopCore();

        try
        {
            await Task.WhenAll(inboundTask, outboundTask, dispatcherTask).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!inboundTask.IsFaulted && !outboundTask.IsFaulted && !dispatcherTask.IsFaulted)
        {
            // Stopping one loop cancels its siblings.
        }
        catch when (Volatile.Read(ref _backgroundFatalException) is { } failure)
        {
            throw failure;
        }

        if (Volatile.Read(ref _backgroundFatalException) is { } fatal) throw fatal;
        if (run.QualityChanged) return false;
        await completed.ConfigureAwait(false);

        return completed == inboundTask && await inboundTask.ConfigureAwait(false);
    }

    private async Task RunOutboundLoopAsync(ConnectionRun run)
    {
        var cancellationToken = run.Lifetime.Token;
        var held = new Dictionary<HvRdpPointerButton, OutboundCommand>();
        async Task ReleaseAsync()
        {
            foreach (var press in held.Values)
            {
                var release = press;
                release.Down = false;
                release.DeltaX = release.DeltaY = 0;
                release.X = (ushort)Math.Min(press.X, _desktop.Width - 1);
                release.Y = (ushort)Math.Min(press.Y, _desktop.Height - 1);
                if (AllowsFastInput(release))
                    await run.Writer.WriteFastPathInputAsync(release, run.Security, _options.PacketTap, cancellationToken).ConfigureAwait(false);
            }
            held.Clear();
        }

        while (!cancellationToken.IsCancellationRequested && await run.Outbound.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
        {
            while (!cancellationToken.IsCancellationRequested && run.Outbound.TryDequeue(out OutboundItem item))
            {
                switch (item.Kind)
                {
                    case OutboundItem.Operation.Input:
                    {
                        var cmd = item.Input;
                        if (!AllowsFastInput(cmd)) break;
                        await run.Writer.WriteFastPathInputAsync(cmd, run.Security, _options.PacketTap, cancellationToken).ConfigureAwait(false);
                        if (cmd.Button != HvRdpPointerButton.None)
                        {
                            if (cmd.Down) held[cmd.Button] = cmd;
                            else held.Remove(cmd.Button);
                        }
                        break;
                    }

                    case OutboundItem.Operation.ReleasePointers:
                        await ReleaseAsync().ConfigureAwait(false);
                        _released.TrySetResult();
                        break;
                    case OutboundItem.Operation.ChangeQuality:
                    {
                        // A second offer can be acknowledged without replacing the encoder.
                        // Coalesce pending requests and negotiate once on a new connection.
                        lock (_qualityGate)
                            if (QualityMode == run.Quality) break;
                        await ReleaseAsync().ConfigureAwait(false);
                        // A GPU-only subscriber may never have requested a CPU snapshot.
                        // Preserve the displayed image before teardown drops the mapping.
                        SyncGpuToCpuIfNeeded();
                        run.QualityChanged = true;
                        return;
                    }
                    case OutboundItem.Operation.DisplayResize:
                    {
                        _dispChannel?.RequestResize(item.Width, item.Height, item.Scale, (ulong)Environment.TickCount64);
                        break;
                    }

                    case OutboundItem.Operation.RawChannelWrite:
                    case OutboundItem.Operation.DynamicChannelWrite:
                        await run.WriteChannelAsync(item, cancellationToken).ConfigureAwait(false);
                        break;
                }
            }
        }
    }
}

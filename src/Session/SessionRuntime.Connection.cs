using HvRDP.Graphics;
using HvRDP.Memory;
using HvRDP.Transport;

namespace HvRDP;

internal sealed partial class SessionRuntime
{
    internal FastPathUpdateBridge CreateUpdates()
    {
        var run = _run;
        return new(_compositor, SignalDispatcher, () => (run.ClassicWidth, run.ClassicHeight), run.Acknowledge);
    }

    internal InboundRouter CreateRouter()
    {
        var run = _run;
        return new(run, id => Graphics.ReceiverFor(id, run.Dynamic.StaticChannelId), SignalDispatcher);
    }

    private async Task<ReconnectReason?> RunConnectionAsync(CancellationToken token, Func<(Stream Read, Stream Write)>? testStreams)
    {
        var run = _run;
        lock (_qualityGate) run.Quality = QualityMode;
        var streams = testStreams?.Invoke();
        if (streams is null)
            Volatile.Write(ref _hadLiveTransport, 1);
        run.Open(streams);
        BindChannels(run);
        var router = CreateRouter();
        var info = await RdpHandshake.ActivateAsync(run, router, CreateUpdates(),
            streams is null, token).ConfigureAwait(false);
        EmitDiagnostic(
            HvRdpDiagnosticKind.SessionActivated,
            HvRdpDiagnosticSeverity.Information,
            state: (info.EnhancedMode ? 1L : 0L) |
                   (info.SupportsUnicodeInput ? 2L : 0L) |
                   (info.SupportsRelativePointer ? 4L : 0L) |
                   ((long)info.SelectedProtocol << 8),
            value: ((long)run.ClassicWidth << 32) | (uint)run.ClassicHeight);
        OnConnectedInternal(info);
        return await RunActiveConnectionAsync(run, router).ConfigureAwait(false);
    }

    private static Task<T> DetachCompletionAsync<T>(Task<T> task)
    {
        var detached = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = task.ContinueWith(
            static (completed, state) =>
            {
                var tcs = (TaskCompletionSource<T>)state!;
                if (completed.IsCanceled) tcs.TrySetCanceled();
                else if (completed.IsFaulted) tcs.TrySetException(completed.Exception!.InnerExceptions);
                else tcs.TrySetResult(completed.Result);
            },
            detached,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        return detached.Task;
    }

    private static Task DetachCompletionAsync(Task task)
    {
        var detached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = task.ContinueWith(
            static (completed, state) =>
            {
                var tcs = (TaskCompletionSource)state!;
                if (completed.IsCanceled) tcs.TrySetCanceled();
                else if (completed.IsFaulted) tcs.TrySetException(completed.Exception!.InnerExceptions);
                else tcs.TrySetResult();
            },
            detached,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        return detached.Task;
    }

    private static Task StartOnWorker(TransportIoWorker? worker, Func<Task> body)
    {
        if (worker is null)
            return body();

        var started = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!worker.Post(() =>
        {
            try { started.TrySetResult(body()); }
            catch (Exception ex) { started.TrySetException(ex); }
        }))
        {
            return body();
        }
        return started.Task.Unwrap();
    }

    private async Task<ReconnectReason?> RunActiveConnectionAsync(ConnectionRun run, InboundRouter router)
    {
        TransportIoWorker? writeWorker = run.Transport.WriteWorker;
        if (writeWorker is not null)
            run.Outbound.ContinuationDispatcher = writeWorker.Post;
        SignalDispatcher();
        var inboundTask = DetachCompletionAsync(router.ReceiveAsync(CreateUpdates()));
        var outboundTask = DetachCompletionAsync(StartOnWorker(writeWorker, () => RunOutboundLoopAsync(run)));
        var dispatcherTask = RunDispatcherLoopAsync(run.Lifetime.Token);

        Task completed = await Task.WhenAny(inboundTask, outboundTask, dispatcherTask).ConfigureAwait(false);
        run.Cancel();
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
        catch when (inboundTask.Exception?.InnerException is HvRdpProtocolException
            { InnerException: DxgiVideoMftDecoder.VideoDecodeFailure })
        {
            // Preserve the decoder's codec and native status if another loop also failed.
            await inboundTask.ConfigureAwait(false);
            throw;
        }
        if (Volatile.Read(ref _backgroundFatalException) is { } fatal) throw fatal;
        if (run.QualityChanged) return ReconnectReason.QualityChanged;
        await completed.ConfigureAwait(false);

        if (completed == inboundTask && await inboundTask.ConfigureAwait(false) &&
            _options.EnhancedMode && !_desktop.BudgetLimited)
            return ReconnectReason.DesktopBudgetFallback;
        return null;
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
                        Graphics.SyncGpuToCpuIfNeeded();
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

            if (!cancellationToken.IsCancellationRequested && run.Outbound.TryConsumeDrainRequest())
            {
                await ReleaseAsync().ConfigureAwait(false);
                _released.TrySetResult();
                return;
            }
        }
    }
}

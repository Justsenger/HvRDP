using HvRDP.Channels;
using HvRDP.Graphics;
using HvRDP.Memory;
using HvRDP.Transport;

namespace HvRDP;

internal sealed partial class SessionRuntime
{
    private async Task RunSessionAsync(CancellationToken cancellationToken, Func<(Stream Read, Stream Write)>? testStreams)
    {
        HvRdpDisconnectInfo disconnectInfo;
        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var reason = await RunAttemptAsync(cancellationToken, testStreams).ConfigureAwait(false);
                if (reason is null || cancellationToken.IsCancellationRequested ||
                    Volatile.Read(ref _disposed) != 0 || !await PrepareNextAsync(reason.Value).ConfigureAwait(false))
                    break;
            }

            bool callerCancelled = cancellationToken.IsCancellationRequested || Volatile.Read(ref _disposed) != 0;
            disconnectInfo = new HvRdpDisconnectInfo(
                callerCancelled ? HvRdpErrorCode.Cancelled : HvRdpErrorCode.None,
                Volatile.Read(ref _run.LastError),
                null,
                CancelledByCaller: callerCancelled);
        }
        catch (HvRdpProtocolException pex)
        {
            disconnectInfo = new HvRdpDisconnectInfo(
                pex.ErrorCode,
                Volatile.Read(ref _run.LastError),
                pex.Message,
                CancelledByCaller: false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested || Volatile.Read(ref _disposed) != 0)
        {
            disconnectInfo = new HvRdpDisconnectInfo(
                HvRdpErrorCode.Cancelled,
                Volatile.Read(ref _run.LastError),
                null,
                CancelledByCaller: true);
        }
        catch (Exception ex)
        {
            HvRdpProtocolException? bg = _backgroundFatalException;
            if (bg is not null)
            {
                disconnectInfo = new HvRdpDisconnectInfo(bg.ErrorCode, Volatile.Read(ref _run.LastError), bg.Message, CancelledByCaller: false);
            }
            else
            {
                disconnectInfo = new HvRdpDisconnectInfo(
                    HvRdpErrorCode.InternalError,
                    Volatile.Read(ref _run.LastError),
                    ex.Message,
                    CancelledByCaller: false);
            }
        }
        finally
        {
            Volatile.Write(ref _connected, 0);
            Volatile.Write(ref _desktop.Ready, 0);
            try { DrainChannelEventsOutsideLocks(); } catch { }
            await _run.DisposeAsync().ConfigureAwait(false);
        }

        var finalInfo = ClassifyDisconnect(disconnectInfo);
        EmitDiagnostic(
            HvRdpDiagnosticKind.SessionDisconnected,
            (finalInfo.CancelledByCaller || finalInfo.ErrorCode == HvRdpErrorCode.None)
                ? HvRdpDiagnosticSeverity.Information
                : HvRdpDiagnosticSeverity.Warning,
            state: (long)finalInfo.ErrorCode,
            value: finalInfo.CancelledByCaller ? 1L : 0L,
            hresult: unchecked((int)finalInfo.NativeSubCode));
        EventDispatch.Raise(Disconnected, finalInfo);
    }

    private HvRdpDisconnectInfo ClassifyDisconnect(HvRdpDisconnectInfo result)
        => Volatile.Read(ref _backgroundFatalException) is { } error
            ? new(error.ErrorCode, Volatile.Read(ref _run.LastError), error.Message, CancelledByCaller: false)
            : result;

    private int _reconnectHResult;

    private async Task<ReconnectReason?> RunAttemptAsync(CancellationToken token,
        Func<(Stream Read, Stream Write)>? testStreams)
    {
        var run = _run;
        long? generation = Graphics.Current?.DeviceGeneration;
        _reconnectHResult = 0;
        try
        {
            return await RunConnectionAsync(token, testStreams).ConfigureAwait(false);
        }
        catch (Exception ex) when (!token.IsCancellationRequested && Volatile.Read(ref _disposed) == 0 &&
            Volatile.Read(ref _backgroundFatalException) is null && Graphics.Current is { } gfx)
        {
            var failure = (ex as HvRdpProtocolException)?.InnerException as DxgiVideoMftDecoder.VideoDecodeFailure;
            if (failure?.Status is < 0 and int hr) Interlocked.CompareExchange(ref _firstVideoError, hr, 0);

            generation ??= gfx.DeviceGeneration;
            if (Graphics.NeedsWorker) await Graphics.GetWorker();
            if (token.IsCancellationRequested || Volatile.Read(ref _disposed) != 0) throw;

            int status = SessionGraphics.DeviceFailureStatus(ex, gfx);
            if (GfxSurfacePipeline.IsDeviceLoss(status))
            {
                if (!gfx.RecoverDevice(status, generation.Value)) throw;
                _reconnectHResult = status;
                return ReconnectReason.GraphicsDeviceLost;
            }

            if (failure is null) throw;
            // VerifyDecodeResult already reported the codec, size and native HRESULT.
            // Unknown codecs and failed H.264 have no lower hardware tier.
            var mask = failure.Codec == VideoCodecMask.Hevc ? VideoCodecMask.Hevc : VideoCodecMask.All;
            if (!gfx.DisableFailedVideoDecoders(mask)) throw;
            _reconnectHResult = failure.Status ?? 0;
            if (!gfx.IsInFrame) Graphics.SyncGpuToCpuIfNeeded();
            return ReconnectReason.VideoDecoderFailed;
        }
        finally
        {
            // Closing a graphics channel drops mappings, decoder state and caps.
            // First classify/recover the stopped run, then close on its owner.
            if (Graphics.NeedsWorker) await Graphics.GetWorker();
            run.CloseChannels();
        }
    }

    internal async ValueTask<bool> PrepareNextAsync(ReconnectReason reason)
    {
        var previous = _run;
        HvRdpSessionOptions? plan;
        lock (_desktop.Gate)
        {
            plan = _desktop.Prepare(previous, _dispChannel!, reason);
            if (plan is null) return false;
            lock (_qualityGate)
                _run = new ConnectionRun(plan, _stopCts.Token, this);
        }

        EmitDiagnostic(
            HvRdpDiagnosticKind.SessionReconnecting,
            reason == ReconnectReason.QualityChanged
                ? HvRdpDiagnosticSeverity.Information
                : HvRdpDiagnosticSeverity.Warning,
            state: (long)reason,
            value: ((long)plan.Width << 32) | (uint)plan.Height,
            hresult: reason is ReconnectReason.VideoDecoderFailed or ReconnectReason.GraphicsDeviceLost
                ? _reconnectHResult
                : unchecked((int)Volatile.Read(ref previous.LastError)));

        bool hadLiveWorkers = previous.Transport?.HasLiveIoWorkers == true;
        await previous.DisposeAsync().ConfigureAwait(false);
        previous = null!;
        if (hadLiveWorkers)
        {
            await WorkerReaper.RunAsync(static () =>
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
            }).ConfigureAwait(false);
        }
        if (Graphics.NeedsWorker) await Graphics.GetWorker();
        if (_stopCts.IsCancellationRequested || Volatile.Read(ref _disposed) != 0) return false;
        bool keepFrame = reason != ReconnectReason.DesktopBudgetFallback;
        Graphics.Current?.ResetConnection(keepFrame);
        if (!keepFrame) _compositor.ResetConnection();
        return true;
    }
}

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

    private async Task<ReconnectReason?> RunAttemptAsync(CancellationToken token,
        Func<(Stream Read, Stream Write)>? testStreams)
    {
        bool graphicsFailure;
        try
        {
            try
            {
                graphicsFailure = await RunConnectionAsync(token, testStreams).ConfigureAwait(false);
            }
            catch (Exception ex) when (!token.IsCancellationRequested && Volatile.Read(ref _disposed) == 0 &&
                Graphics.Current is { IsHardwareD3D11: true } gfx)
            {
                await Graphics.GetWorker();
                int status = SessionGraphics.DeviceFailureStatus(ex, gfx);
                if (!GfxSurfacePipeline.IsDeviceLoss(status) || !gfx.RecoverDevice(status)) throw;
                return ReconnectReason.GraphicsDeviceLost;
            }
        }
        catch (HvRdpProtocolException ex) when (ex.InnerException is DxgiVideoMftDecoder.VideoDecodeFailure failure)
        {
            if (failure.Status is int hr) Interlocked.CompareExchange(ref _firstVideoError, hr, 0);
            if (token.IsCancellationRequested || Volatile.Read(ref _disposed) != 0 ||
                Graphics.Current?.DisableFailedVideoDecoders() != true) throw;
            return ReconnectReason.VideoDecoderFailed;
        }

        if (_run.QualityChanged) return ReconnectReason.QualityChanged;
        if (graphicsFailure && _options.EnhancedMode && !_desktop.BudgetLimited)
            return ReconnectReason.DesktopBudgetFallback;
        return null;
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
            hresult: reason == ReconnectReason.VideoDecoderFailed
                ? Volatile.Read(ref _firstVideoError)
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
        if (Graphics.Current is { IsHardwareD3D11: true }) await Graphics.GetWorker();
        bool keepFrame = reason != ReconnectReason.DesktopBudgetFallback;
        Graphics.Current?.ResetConnection(keepFrame);
        if (!keepFrame) _compositor.ResetConnection();
        return true;
    }
}

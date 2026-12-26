using HvRDP.Channels;
using HvRDP.Protocol;

namespace HvRDP;

internal sealed partial class SessionRuntime
{
    /// <summary>
    /// Internal test seam executing the real steady-state 3-loop runtime (<c>Inbound</c> + <c>Outbound</c> + <c>Dispatcher</c>)
    /// and <see cref="Disconnected"/> event emission against an in-memory duplex stream without opening a VMMS socket.
    /// </summary>
    internal async Task<HvRdpDisconnectInfo> RunSteadyStateForTestingAsync(
        Stream serverToClientStream,
        Stream clientToServerStream,
        ushort userChannelId,
        ushort ioChannelId,
        ushort messageChannelId,
        uint shareId,
        ReadOnlyMemory<ushort> staticChannelIds,
        IRdpSecurityLayer? securityLayer = null)
    {
        HvRdpDisconnectInfo disconnectInfo;
        var run = _run;
        run.Open((serverToClientStream, clientToServerStream));
        run.UserId = userChannelId;
        run.IoId = ioChannelId;
        run.MessageId = messageChannelId;
        run.ShareId = shareId;
        run.Security = securityLayer;
        BindChannels(run);
        run.Channels.BindServerChannelIds(staticChannelIds.Span);
        run.SetInputFlags(0x01BD);
        OnConnectedInternal(new HvRdpConnectedInfo(
            EnhancedMode: _options.EnhancedMode,
            SupportsUnicodeInput: _options.EnhancedMode,
            SupportsRelativePointer: _options.EnhancedMode,
            SelectedProtocol: RdpNegotiationProtocols.ProtocolHybrid));

        try
        {
            await RunActiveConnectionAsync(run, CreateRouter()).ConfigureAwait(false);
            bool callerCancelled = _stopCts.IsCancellationRequested || Volatile.Read(ref _disposed) != 0;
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
        catch (OperationCanceledException) when (_stopCts.IsCancellationRequested || Volatile.Read(ref _disposed) != 0)
        {
            disconnectInfo = new HvRdpDisconnectInfo(
                HvRdpErrorCode.Cancelled,
                Volatile.Read(ref _run.LastError),
                null,
                CancelledByCaller: true);
        }
        finally
        {
            Volatile.Write(ref _connected, 0);
            Volatile.Write(ref _desktop.Ready, 0);
            if (Graphics.Current is { IsHardwareD3D11: true }) await Graphics.GetWorker();
            run.CloseChannels();
            try { DrainPendingCallbacksOutsideLocks(); } catch { }
            await run.DisposeAsync().ConfigureAwait(false);
        }

        disconnectInfo = ClassifyDisconnect(disconnectInfo);
        EventDispatch.Raise(Disconnected, disconnectInfo);
        return disconnectInfo;
    }
}

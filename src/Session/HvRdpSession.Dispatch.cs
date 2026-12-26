using HvRDP.Channels;
using HvRDP.Graphics;
using HvRDP.Memory;
using HvRDP.Protocol;
using HvRDP.Transport;

namespace HvRDP;

public sealed partial class HvRdpSession
{
    private async Task<bool> RunInboundLoopAsync(
        VmConnectTransport transport,
        TransportReadBuffer recvState,
        StaticChannelMux staticMux,
        RdpAutoDetect autoDetect,
        ushort userChannelId,
        ushort ioChannelId,
        ushort messageChannelId,
        uint initialShareId,
        IRdpSecurityLayer? securityLayer,
        CancellationTokenSource runtimeCts)
    {
        CancellationToken token = runtimeCts.Token;
        bool graphicsFailure = false;
        uint currentShareId = initialShareId;
        var fastPath = new FastPathCodec();
        var updateBridge = new FastPathUpdateBridge(this);

        var slowBatch = new List<ParsedSlowPathPdu>(4);
        while (!token.IsCancellationRequested)
        {
            FramedPduHeader header;
            ReadOnlyMemory<byte> frame;
            try
            {
                (header, frame) = await recvState.TryReadNextFramedPduOrEofAsync(transport, token).ConfigureAwait(false);
            }
            catch (IOException) when (graphicsFailure && !token.IsCancellationRequested)
            {
                return true;
            }
            if (frame.IsEmpty)
                return graphicsFailure;

            autoDetect.RecordInboundFrameBytes(frame.Length);

            if (header.Kind == FramedPduKind.FastPath)
            {
                _options.PacketTap?.OnPacket(HvRdpPacketDirection.Inbound, HvRdpPacketLayer.FastPath, "FASTPATH", frame.Span);
                fastPath.ProcessFastPathOutputFrame(frame, header.HeaderLength, securityLayer, updateBridge);
                continue;
            }

            if (!McsSession.TryInspectDomainPduTpkt(frame, out McsDomainPduType mcsType, out McsSendDataIndication sendData, out _))
                throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Malformed steady-state MCS Domain PDU.");

            if (mcsType == McsDomainPduType.DisconnectProviderUltimatum)
                return graphicsFailure;

            if (mcsType != McsDomainPduType.SendDataIndication)
                continue;

            if (messageChannelId != 0 && sendData.ChannelId == messageChannelId)
            {
                _options.PacketTap?.OnPacket(HvRdpPacketDirection.Inbound, HvRdpPacketLayer.Transport, "MCS_MSGCHANNEL", sendData.Payload.Span);
                if (!autoDetect.TryProcessMessageChannelPayload(sendData.Payload.Span, securityLayer, (ulong)Environment.TickCount64, out byte[]? autoRsp))
                    throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Malformed steady-state Auto-Detect / MessageChannel PDU.");

                if (autoRsp is not null)
                {
                    _options.PacketTap?.OnPacket(HvRdpPacketDirection.Outbound, HvRdpPacketLayer.Transport, "AUTODETECT_RSP", autoRsp);
                    await transport.WriteMcsSendDataAsync(userChannelId, messageChannelId, RdpActivationAndPdu.SecAutodetectRsp, autoRsp, securityLayer, token).ConfigureAwait(false);
                }
                continue;
            }

            if (sendData.ChannelId != ioChannelId)
            {
                if (GraphicsReceiver(sendData.ChannelId) is { } receiver)
                    await receiver;
                _ = staticMux.TryProcessChannelData(sendData.ChannelId, sendData.Payload.Span, securityLayer);
                continue;
            }

            _options.PacketTap?.OnPacket(HvRdpPacketDirection.Inbound, HvRdpPacketLayer.Transport, "SLOWPATH_IO", sendData.Payload.Span);

            if (!RdpActivationAndPdu.TryParseSlowPathIoPayloads(
                sendData.Payload,
                expectBasicSecurityHeader: false,
                securityLayer,
                out bool isLicensing,
                slowBatch))
            {
                throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Malformed steady-state Slow-Path Share Data PDU.");
            }

            if (isLicensing)
                continue;

            foreach (ParsedSlowPathPdu slowPdu in slowBatch)
            {
                switch (slowPdu.Kind)
                {
                    case SlowPathDataPduKind.DeactivateAll:
                        ApplyInputCapabilities(0);
                        updateBridge.ResetFrame();
                        fastPath.Reset();
                        break;

                    case SlowPathDataPduKind.DemandActive:
                        currentShareId = slowPdu.DemandActive.ShareId;
                        Volatile.Write(ref _activeShareId, currentShareId);
                        ApplyInputCapabilities(0);
                        updateBridge.ResetFrame();
                        await SendActivationFinalizationAsync(transport, slowPdu.DemandActive, userChannelId, ioChannelId, securityLayer, token).ConfigureAwait(false);
                        ApplyActivation(slowPdu.DemandActive);
                        break;

                    case SlowPathDataPduKind.SaveSessionInfo:
                        // INFOTYPE_LOGON (0), INFOTYPE_LOGON_LONG (1), INFOTYPE_LOGON_PLAINNOTIFY (2)
                        if (slowPdu.SaveSessionInfoType <= 2u)
                        {
                            Interlocked.Exchange(ref _loginCompletedPending, 1);
                            SignalDispatcher();
                        }
                        break;

                    case SlowPathDataPduKind.SetErrorInfo:
                        graphicsFailure = slowPdu.ErrorInfoCode == 0x0000112Fu;
                        if (slowPdu.ErrorInfoCode != 0)
                            Volatile.Write(ref _lastServerErrorInfo, slowPdu.ErrorInfoCode);
                        break;

                    case SlowPathDataPduKind.Update:
                        fastPath.ProcessSlowPathUpdatePayload(slowPdu.UpdatePayload, updateBridge);
                        break;

                    case SlowPathDataPduKind.AutoDetectRequest:
                    {
                        if (!autoDetect.TryProcessRequestPdu(slowPdu.UpdatePayload.Span, (ulong)Environment.TickCount64, out byte[]? autoRsp))
                            throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Malformed Slow-Path Auto-Detect Request PDU.");

                        if (autoRsp is not null)
                        {
                            _options.PacketTap?.OnPacket(HvRdpPacketDirection.Outbound, HvRdpPacketLayer.Transport, "AUTODETECT_RSP", autoRsp);
                            if (messageChannelId != 0)
                            {
                                await transport.WriteMcsSendDataAsync(userChannelId, messageChannelId, RdpActivationAndPdu.SecAutodetectRsp, autoRsp, securityLayer, token).ConfigureAwait(false);
                            }
                            else if (currentShareId != 0)
                            {
                                byte[] shareRsp = RdpActivationAndPdu.BuildAutoDetectResponseShareDataPayload(currentShareId, userChannelId, autoRsp, securityLayer: null);
                                await transport.WriteMcsSendDataAsync(userChannelId, ioChannelId, 0, shareRsp, securityLayer, token).ConfigureAwait(false);
                            }
                            else
                            {
                                await transport.WriteMcsSendDataAsync(userChannelId, ioChannelId, RdpActivationAndPdu.SecAutodetectRsp, autoRsp, securityLayer, token).ConfigureAwait(false);
                            }
                        }
                        break;
                    }

                    case SlowPathDataPduKind.AutoDetectResponse:
                    {
                        if (!autoDetect.TryProcessResponsePdu(slowPdu.UpdatePayload.Span))
                            throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Malformed Slow-Path Auto-Detect Response PDU.");
                        break;
                    }
                }
            }
        }
        return false;
    }

    private async Task RunOutboundLoopAsync(
        VmConnectTransport transport,
        ushort userChannelId,
        IRdpSecurityLayer? securityLayer,
        CancellationToken cancellationToken)
    {
        var held = new Dictionary<HvRdpPointerButton, OutboundCommand>();
        async Task ReleaseAsync()
        {
            foreach (var press in held.Values)
            {
                var release = press;
                release.Down = false;
                release.DeltaX = release.DeltaY = 0;
                release.X = (ushort)Math.Min(press.X, _desktopWidth - 1);
                release.Y = (ushort)Math.Min(press.Y, _desktopHeight - 1);
                if (AllowsFastInput(release))
                    await transport.WriteFastPathInputAsync(release, securityLayer, _options.PacketTap, cancellationToken).ConfigureAwait(false);
            }
            held.Clear();
        }

        while (!cancellationToken.IsCancellationRequested && await _inputQueue.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
        {
            while (!cancellationToken.IsCancellationRequested && _inputQueue.TryDequeue(out OutboundCommand cmd))
            {
                switch (cmd.Kind)
                {
                    case OutboundCommandKind.ScanCode:
                    case OutboundCommandKind.PauseKey:
                    case OutboundCommandKind.UnicodeKey:
                    case OutboundCommandKind.KeyboardSync:
                    case OutboundCommandKind.AbsolutePointer:
                    case OutboundCommandKind.RelativePointer:
                    {
                        if (!AllowsFastInput(cmd)) break;
                        await transport.WriteFastPathInputAsync(cmd, securityLayer, _options.PacketTap, cancellationToken).ConfigureAwait(false);
                        if (cmd.Button != HvRdpPointerButton.None)
                        {
                            if (cmd.Down) held[cmd.Button] = cmd;
                            else held.Remove(cmd.Button);
                        }
                        break;
                    }

                    case OutboundCommandKind.ReleasePointers:
                        await ReleaseAsync().ConfigureAwait(false);
                        _released.TrySetResult();
                        break;
                    case OutboundCommandKind.ChangeQuality:
                    {
                        // A second offer can be acknowledged without replacing the encoder.
                        // Coalesce pending requests and negotiate once on a new connection.
                        lock (_qualityGate)
                            if (QualityMode == _connectionQuality) break;
                        await ReleaseAsync().ConfigureAwait(false);
                        // A GPU-only subscriber may never have requested a CPU snapshot.
                        // Preserve the displayed image before teardown drops the mapping.
                        SyncGpuToCpuIfNeeded();
                        Volatile.Write(ref _rehandshake, 1);
                        return;
                    }
                    case OutboundCommandKind.DisplayResize:
                    {
                        int reqWidth = (int)(cmd.AuxA & 0xFFFFu);
                        int reqHeight = (int)(cmd.AuxA >> 16);
                        uint reqScale = cmd.AuxB;
                        _dispChannel?.RequestResize(reqWidth, reqHeight, reqScale, (ulong)Environment.TickCount64);
                        break;
                    }

                    case OutboundCommandKind.RawChannelWrite:
                    {
                        if (cmd.Payload is { Length: > 0 } payload && cmd.ChannelId != 0)
                        {
                            if (cmd.AuxA == 0)
                                await transport.WriteMcsSendDataAsync(userChannelId, cmd.ChannelId, 0, payload, securityLayer, cancellationToken).ConfigureAwait(false);
                            else
                                for (int offset = 0; offset < payload.Length; offset += StaticChannelMux.ChannelChunkLength)
                                {
                                    byte[] part = StaticChannelMux.MakeChunk(payload, offset, cmd.AuxA == 2);
                                    await transport.WriteMcsSendDataAsync(userChannelId, cmd.ChannelId, 0, part, securityLayer, cancellationToken).ConfigureAwait(false);
                                }
                        }
                        break;
                    }
                }
            }
        }
    }

    internal async Task RunDispatcherLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            int waitMs = await DispatcherDelayAsync().ConfigureAwait(false);
            _ = await _dispatcherSignal.WaitAsync(waitMs, cancellationToken).ConfigureAwait(false);
            _ = await DispatcherDelayAsync().ConfigureAwait(false);
            DrainPendingCallbacksOutsideLocks();
        }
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

        if (Interlocked.Exchange(ref _loginCompletedPending, 0) != 0)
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
            lock (_gfxEventGate)
            {
                if (_pendingGfxCapsEvents.Count == 0)
                    break;
                item = _pendingGfxCapsEvents.Dequeue();
            }

            bool localScale = _options.EnhancedMode && item.Version == RdpgfxCapVersions.V81;
            if (localScale != _lastDispatchedLocalDesktopScale)
            {
                _lastDispatchedLocalDesktopScale = localScale;
                RaiseEventSafely(DesktopScaleModeChanged);
            }

            if (item.IsConfirm)
                RaiseEventSafely(GfxCapsConfirmed, item.Version);
        }
    }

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
        await using var transport = new VmConnectTransport(serverToClientStream, clientToServerStream);
        _activeTransport = transport;
        _activeUserChannelId = userChannelId;
        _activeIoChannelId = ioChannelId;
        _activeMessageChannelId = messageChannelId;
        Volatile.Write(ref _activeShareId, shareId);
        _activeSecurityLayer = securityLayer;

        var staticMux = _staticMux ?? new StaticChannelMux(EnqueueRawStaticChannelWrite, _options.PacketTap);
        staticMux.BindServerChannelIds(staticChannelIds.Span);

        using var runtimeCts = CancellationTokenSource.CreateLinkedTokenSource(_stopCts.Token);
        var recvState = new TransportReadBuffer();
        var autoDetect = new RdpAutoDetect(SetAutoDetectMetricsInternal);

        ApplyInputCapabilities(0x01BD);
        OnConnectedInternal(new HvRdpConnectedInfo(
            EnhancedMode: _options.EnhancedMode,
            SupportsUnicodeInput: _options.EnhancedMode,
            SupportsRelativePointer: _options.EnhancedMode,
            SelectedProtocol: RdpNegotiationProtocols.ProtocolHybrid));

        try
        {
            await RunActiveConnectionAsync(transport, recvState, staticMux, autoDetect,
                userChannelId, ioChannelId, messageChannelId, shareId, securityLayer, runtimeCts).ConfigureAwait(false);

            bool callerCancelled = _stopCts.IsCancellationRequested || Volatile.Read(ref _disposed) != 0;
            disconnectInfo = new HvRdpDisconnectInfo(
                callerCancelled ? HvRdpErrorCode.Cancelled : HvRdpErrorCode.None,
                Volatile.Read(ref _lastServerErrorInfo),
                null,
                CancelledByCaller: callerCancelled);
        }
        catch (HvRdpProtocolException pex)
        {
            disconnectInfo = new HvRdpDisconnectInfo(
                pex.ErrorCode,
                Volatile.Read(ref _lastServerErrorInfo),
                pex.Message,
                CancelledByCaller: false);
        }
        catch (OperationCanceledException) when (_stopCts.IsCancellationRequested || Volatile.Read(ref _disposed) != 0)
        {
            disconnectInfo = new HvRdpDisconnectInfo(
                HvRdpErrorCode.Cancelled,
                Volatile.Read(ref _lastServerErrorInfo),
                null,
                CancelledByCaller: true);
        }
        finally
        {
            Volatile.Write(ref _connected, 0);
            Volatile.Write(ref _displayReady, 0);
            if (CurrentGraphics is { IsHardwareD3D11: true }) await GetGraphicsWorker();
            try { staticMux.DisconnectAll(); } catch { }
            try { DrainPendingCallbacksOutsideLocks(); } catch { }
            _activeTransport = null;
        }

        disconnectInfo = ClassifyDisconnect(disconnectInfo);
        RaiseEventSafely(Disconnected, disconnectInfo);
        return disconnectInfo;
    }
}

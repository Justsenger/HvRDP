using System.Runtime.InteropServices;
using HvRDP.Channels;
using HvRDP.Codecs;
using HvRDP.Graphics;
using HvRDP.Memory;
using HvRDP.Protocol;
using HvRDP.Security;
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

    internal sealed class FastPathUpdateBridge(HvRdpSession owner) : IFastPathUpdateSink
    {
        public void OnPointerHidden()
        {
            owner._compositor.SetCursorShape([], 0, 0, 0, 0, out bool changed);
            if (changed)
                owner.SignalDispatcher();
        }

        private readonly NsCodecDecoder _nsc = new();
        private readonly RemoteFxDecoder _rfx = new();
        private readonly RleBitmapDecoder _rle = new();
        private readonly PlanarDecoder _planar = new();
        private readonly Region16 _rfxInvalid = new();
        private byte[] _decodeScratch = [];

        public void OnPointerDefault()
        {
            // Handled via OnPointerShape(DefaultSystemArrow) right after OnPointerDefault in FastPathCodec.
        }

        public void OnPointerPosition(int x, int y)
        {
            if (owner._compositor.SetCursorPosition(x, y))
                owner.SignalDispatcher();
        }

        public void OnPointerShape(DecodedPointerImage image)
        {
            if (owner._compositor.SetCursorShape(image.BgraPixels, image.Width, image.Height, image.HotX, image.HotY, out bool changed) && changed)
                owner.SignalDispatcher();
        }

        private bool _inFrame, _surfaceUpdated;

        public void OnSurfaceBatchEnd()
        {
            if (!_inFrame && _surfaceUpdated)
            {
                _surfaceUpdated = false;
                owner.SignalDispatcher();
            }
        }

        internal void ResetFrame()
        {
            _inFrame = _surfaceUpdated = false;
            owner._compositor.SetSurfaceFrameOpen(false);
        }

        public void OnSurfaceFrameMarker(bool isBegin, uint frameId)
        {
            _inFrame = isBegin;
            owner._compositor.SetSurfaceFrameOpen(isBegin);
            if (!isBegin)
            {
                _surfaceUpdated = false;
                uint shareId = Volatile.Read(ref owner._activeShareId);
                ushort userCh = owner._activeUserChannelId;
                ushort ioCh = owner._activeIoChannelId;
                if (shareId != 0 && userCh != 0 && ioCh != 0)
                {
                    byte[] ackPayload = RdpActivationAndPdu.BuildSurfaceFrameAcknowledgeMcsPayload(
                        shareId,
                        userCh,
                        frameId,
                        securityLayer: null);
                    owner.EnqueueRawStaticChannelWrite(ioCh, ackPayload);
                }
                owner.SignalDispatcher();
            }
        }

        public void OnSurfaceBits(in SurfaceBitsCommand command)
        {
            int deskW = owner._classicWidth, deskH = owner._classicHeight;
            if (deskW <= 0 || deskH <= 0)
                return;

            int w = command.DestRight - command.DestLeft;
            int h = command.DestBottom - command.DestTop;
            if (w <= 0 || h <= 0 || command.Width <= 0 || command.Height <= 0)
                return;

            if (command.CodecId == 0 && command.BitsPerPixel == 8)
                throw IndexedColorUnsupported();

            if (command.CodecId == 0 && command.BitsPerPixel is 32 or 24 or 16 or 15)
            {
                if (command.Width >= w && command.Height >= h)
                {
                    _surfaceUpdated |= BlitUncompressedSubRectToCompositor(
                        command.DestLeft,
                        command.DestTop,
                        w,
                        h,
                        command.Width,
                        command.Height,
                        command.BitsPerPixel,
                        command.BitmapData.Span);
                }
                return;
            }

            if (command.CodecId == RdpActivationAndPdu.CodecIdNsCodec)
            {
                if (!EnsureScratch(command.Width, command.Height, out int stride))
                    return;

                if (_nsc.TryDecompress(
                    command.BitmapData.Span,
                    command.Width,
                    command.Height,
                    _decodeScratch,
                    stride,
                    0,
                    0,
                    command.Width,
                    command.Height,
                    dstHasAlpha: false,
                    flipVertical: true))
                {
                    var destRect = new HvRdpRect(command.DestLeft, command.DestTop, command.DestLeft + Math.Min(w, command.Width), command.DestTop + Math.Min(h, command.Height));
                    _surfaceUpdated |= owner._compositor.SubmitSubRectBgra32(deskW, deskH, destRect, _decodeScratch, stride, destRect.Height, bottomUp: false);
                }
                return;
            }

            if (command.CodecId is RdpActivationAndPdu.CodecIdRemoteFx or RdpActivationAndPdu.CodecIdImageRemoteFx)
            {
                int boxW = Math.Max(w, command.Width);
                int boxH = Math.Max(h, command.Height);
                int alignedW = (boxW + 63) & ~63;
                int alignedH = (boxH + 63) & ~63;
                if (!EnsureScratch(alignedW, alignedH, out int stride))
                    return;

                if (_rfx.TryDecode(
                    command.BitmapData.Span,
                    _decodeScratch,
                    stride,
                    dstHasAlpha: false,
                    alignedW,
                    alignedH,
                    destLeft: 0,
                    destTop: 0,
                    _rfxInvalid))
                {
                    ReadOnlySpan<HvRdpRect> rects = _rfxInvalid.Rectangles;
                    for (int i = 0; i < rects.Length; i++)
                    {
                        HvRdpRect r = rects[i];
                        int rx = r.Left;
                        int ry = r.Top;
                        if (rx < 0 || ry < 0 || r.Right > w || r.Bottom > h)
                        {
                            if (!CheckedRect.TryClamp(rx, ry, r.Right, r.Bottom, w, h, out r))
                                continue;
                            rx = r.Left;
                            ry = r.Top;
                        }

                        var deskRect = new HvRdpRect(command.DestLeft + rx, command.DestTop + ry, command.DestLeft + r.Right, command.DestTop + r.Bottom);
                        ReadOnlySpan<byte> subSlice = _decodeScratch.AsSpan(ry * stride + rx * 4);
                        _surfaceUpdated |= owner._compositor.SubmitSubRectBgra32(deskW, deskH, deskRect, subSlice, stride, r.Height, bottomUp: false);
                    }
                }
            }
        }

        public void OnLegacyBitmapUpdate(ReadOnlySpan<LegacyBitmapRectUpdate> rectangles)
        {
            int deskW = owner._classicWidth, deskH = owner._classicHeight;
            if (deskW <= 0 || deskH <= 0)
                return;

            bool any = false;
            for (int i = 0; i < rectangles.Length; i++)
            {
                ref readonly LegacyBitmapRectUpdate r = ref rectangles[i];
                int w = r.DestRight - r.DestLeft;
                int h = r.DestBottom - r.DestTop;
                if (w <= 0 || h <= 0 || r.Width <= 0 || r.Height <= 0)
                    continue;

                if (r.BitsPerPixel == 8) throw IndexedColorUnsupported();
                if (!r.IsCompressed)
                {
                    if (BlitUncompressedSubRectToCompositor(r.DestLeft, r.DestTop, w, h, r.Width, r.Height, r.BitsPerPixel, r.BitmapData.Span))
                        any = true;
                }
                else if (r.BitsPerPixel == 32)
                {
                    // 32-bpp compressed TS_BITMAP_DATA uses RDP 6.0 Planar (bottom-up).
                    if (!EnsureScratch(r.Width, r.Height, out int stride))
                        continue;

                    if (_planar.TryDecompress(
                        r.BitmapData.Span,
                        r.Width,
                        r.Height,
                        _decodeScratch,
                        stride,
                        0,
                        0,
                        r.Width,
                        r.Height,
                        dstHasAlpha: false,
                        flipVertical: true))
                    {
                        var destRect = new HvRdpRect(r.DestLeft, r.DestTop, r.DestLeft + Math.Min(w, r.Width), r.DestTop + Math.Min(h, r.Height));
                        if (owner._compositor.SubmitSubRectBgra32(deskW, deskH, destRect, _decodeScratch, stride, destRect.Height, bottomUp: false))
                            any = true;
                    }
                }
                else if (r.BitsPerPixel is 15 or 16 or 24)
                {
                    if (!EnsureScratch(r.Width, r.Height, out int stride))
                        continue;

                    if (_rle.TryDecompressToBgra32(
                        r.BitmapData.Span,
                        r.Width,
                        r.Height,
                        r.BitsPerPixel,
                        _decodeScratch,
                        stride,
                        0,
                        0,
                        r.Width,
                        r.Height,
                        flipVertical: true))
                    {
                        var destRect = new HvRdpRect(r.DestLeft, r.DestTop, r.DestLeft + Math.Min(w, r.Width), r.DestTop + Math.Min(h, r.Height));
                        if (owner._compositor.SubmitSubRectBgra32(deskW, deskH, destRect, _decodeScratch, stride, destRect.Height, bottomUp: false))
                            any = true;
                    }
                }
            }

            if (any)
                owner.SignalDispatcher();
        }

        private bool EnsureScratch(int width, int height, out int stride)
        {
            if (!CheckedRect.TryValidateSurface(width, height, HvRdpLimits.MaxFrameBufferBytes, out stride, out int totalBytes))
                return false;

            if (_decodeScratch.Length < totalBytes)
                _decodeScratch = new byte[totalBytes];
            return true;
        }

        private bool BlitUncompressedSubRectToCompositor(
            int destLeft,
            int destTop,
            int paintWidth,
            int paintHeight,
            int bitmapWidth,
            int bitmapHeight,
            int bpp,
            ReadOnlySpan<byte> srcData)
        {
            int deskW = owner._classicWidth, deskH = owner._classicHeight;
            if (paintWidth > bitmapWidth || paintHeight > bitmapHeight || deskW <= 0 || deskH <= 0)
                return false;

            var rect = new HvRdpRect(destLeft, destTop, destLeft + paintWidth, destTop + paintHeight);
            if (bpp == 32)
                return owner._compositor.SubmitSubRectBgra32(deskW, deskH, rect, srcData,
                    bitmapWidth * 4, bitmapHeight, bottomUp: true);

            if (bpp is not (15 or 16 or 24) || !EnsureScratch(bitmapWidth, bitmapHeight, out int stride))
                return false;

            return RleBitmapDecoder.TryConvertUncompressedToBgra32(srcData, bitmapWidth, bitmapHeight, bpp,
                    _decodeScratch, stride, 0, 0, paintWidth, paintHeight, flipVertical: true)
                && owner._compositor.SubmitSubRectBgra32(deskW, deskH, rect, _decodeScratch,
                    stride, paintHeight, bottomUp: false);
        }

        private static HvRdpProtocolException IndexedColorUnsupported()
            => new(HvRdpErrorCode.CodecError, "Indexed bitmap requires a negotiated color palette.");
    }

    internal sealed class TransportReadBuffer
    {
        private byte[] _buffer = new byte[65536];
        private int _filled;
        private int _consumed;

        public int UnreadByteCount => _filled - _consumed;

        public void EnsureNoUnreadBytesBeforeTlsUpgrade()
        {
            int unread = _filled - _consumed;
            if (unread != 0)
            {
                throw new HvRdpProtocolException(
                    HvRdpErrorCode.ProtocolViolation,
                    $"Cannot upgrade inner transport to TLS with {unread} unconsumed pre-read bytes after X.224 Connection Confirm.");
            }
        }

        public async Task<ReadOnlyMemory<byte>> ReadNextPduAsync(
            VmConnectTransport transport,
            bool expectTpktOnly,
            CancellationToken cancellationToken)
        {
            var (hdr, frame) = await ReadNextFramedPduAsync(transport, cancellationToken).ConfigureAwait(false);
            if (expectTpktOnly && hdr.Kind != FramedPduKind.Tpkt)
            {
                throw new HvRdpProtocolException(
                    HvRdpErrorCode.ProtocolViolation,
                    "Expected X.224/MCS TPKT PDU during handshake, but received FastPath frame.");
            }
            return frame;
        }

        public async Task<(FramedPduHeader Header, ReadOnlyMemory<byte> Frame)> ReadNextFramedPduAsync(
            VmConnectTransport transport,
            CancellationToken cancellationToken)
        {
            var (hdr, frame) = await TryReadNextFramedPduOrEofAsync(transport, cancellationToken).ConfigureAwait(false);
            if (frame.IsEmpty)
            {
                throw new HvRdpProtocolException(
                    HvRdpErrorCode.ProtocolViolation,
                    "VMMS closed connection unexpectedly before completing RDP PDU.");
            }
            return (hdr, frame);
        }

        public async Task<(FramedPduHeader Header, ReadOnlyMemory<byte> Frame)> TryReadNextFramedPduOrEofAsync(
            VmConnectTransport transport,
            CancellationToken cancellationToken)
        {
            while (true)
            {
                int available = _filled - _consumed;
                if (available > 0)
                {
                    ReadOnlySpan<byte> window = _buffer.AsSpan(_consumed, available);
                    if (TpktFastPathFramer.TryInspectFrame(window, out FramedPduHeader hdr, out HvRdpErrorCode err, out string? msg))
                    {
                        ReadOnlyMemory<byte> slice = _buffer.AsMemory(_consumed, hdr.TotalLength);
                        _consumed += hdr.TotalLength;
                        if (_consumed == _filled)
                        {
                            _consumed = 0;
                            _filled = 0;
                        }
                        return (hdr, slice);
                    }

                    if (err != HvRdpErrorCode.None)
                        throw new HvRdpProtocolException(err, msg ?? "Malformed inbound PDU frame.");
                }

                CompactOrGrow();

                int read = await transport.ReadAsync(_buffer.AsMemory(_filled), cancellationToken).ConfigureAwait(false);
                if (read <= 0)
                {
                    if (_filled - _consumed == 0)
                        return (default, ReadOnlyMemory<byte>.Empty);

                    throw new HvRdpProtocolException(
                        HvRdpErrorCode.ProtocolViolation,
                        "Connection closed mid-PDU with trailing partial bytes.");
                }

                _filled += read;
            }
        }

        private void CompactOrGrow()
        {
            int available = _filled - _consumed;
            if (_consumed > 0 && (_buffer.Length - _filled < 16384))
            {
                if (available > 0)
                    _buffer.AsSpan(_consumed, available).CopyTo(_buffer);
                _filled = available;
                _consumed = 0;
            }

            if (_buffer.Length - _filled < 16384)
            {
                if (_buffer.Length >= HvRdpLimits.MaxPduBytes + 65536)
                {
                    throw new HvRdpProtocolException(
                        HvRdpErrorCode.QuotaExceeded,
                        $"Inbound receive buffer exceeded {HvRdpLimits.MaxPduBytes} bytes without completing a PDU.");
                }

                int nextCap = Math.Min(HvRdpLimits.MaxPduBytes + 65536, _buffer.Length * 2);
                byte[] next = new byte[nextCap];
                if (available > 0)
                    _buffer.AsSpan(_consumed, available).CopyTo(next);
                _buffer = next;
                _filled = available;
                _consumed = 0;
            }
        }
    }
}

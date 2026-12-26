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
    private async Task<bool> RunConnectionAsync(CancellationToken cancellationToken, Func<(Stream Read, Stream Write)>? testStreams)
    {
        lock (_qualityGate) _connectionQuality = QualityMode;
        var streams = testStreams?.Invoke();
        await using var transport = streams is { } pair
            ? new VmConnectTransport(pair.Read, pair.Write)
            : new VmConnectTransport();
        _activeTransport = transport;
        using var runtimeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        nint stopEvent = unsafeCreateManualResetEvent();
        lock (_stopEventGate)
            _nativeStopEvent = stopEvent;

        StaticChannelMux? staticMux = null;
        FbrBasicChannel? fbrChannel = null;

        try
        {
            var recvState = new TransportReadBuffer();
            var autoDetect = new RdpAutoDetect(SetAutoDetectMetricsInternal);
            IRdpSecurityLayer? securityLayer = null;
            ushort userChannelId;
            ushort ioChannelId;
            ushort messageChannelId;
            uint shareId;
            uint selectedProtocol;
            DemandActiveInfo demandInfo;

            staticMux = _staticMux ?? new StaticChannelMux(EnqueueRawStaticChannelWrite, _options.PacketTap);
            var drdynvc = _drdynvc ?? new DrdynvcMux(staticMux, _options.PacketTap);

            if (!_options.EnhancedMode)
            {
                fbrChannel = new FbrBasicChannel(
                    _compositor,
                    stopEvent,
                    SignalDispatcher,
                    ReportBackgroundFatalError);
                drdynvc.RegisterListener(fbrChannel);
            }

            // Phase 1: Bounded Connect + CredSSP + X.224 + MCS + Activation Handshake
            using (var handshakeTimeoutCts = new CancellationTokenSource(_options.ConnectTimeout))
            using (var handshakeCts = CancellationTokenSource.CreateLinkedTokenSource(runtimeCts.Token, handshakeTimeoutCts.Token))
            {
                CancellationToken hsToken = handshakeCts.Token;
                try
                {
                    if (streams is null)
                    {
                        await transport.ConnectAndUpgradeTlsAsync(_options.VmId, _options.EnhancedMode, _options.PacketTap, hsToken).ConfigureAwait(false);
                        using var credSsp = new CredSspClient();
                        await credSsp.AuthenticateAsync(transport, _options.PacketTap, hsToken).ConfigureAwait(false);
                    }

                    // Inner X.224 Connection Request (strictly no PROTOCOL_HYBRID_EX over VMMS)
                    byte[] x224Req = X224Negotiation.BuildConnectionRequest(
                        RdpNegotiationProtocols.ProtocolHybrid | RdpNegotiationProtocols.ProtocolSsl);
                    _options.PacketTap?.OnPacket(HvRdpPacketDirection.Outbound, HvRdpPacketLayer.Transport, "X224_CR", x224Req);
                    await transport.WriteAsync(x224Req, hsToken).ConfigureAwait(false);

                    ReadOnlyMemory<byte> x224RespFrame = await recvState.ReadNextPduAsync(transport, expectTpktOnly: true, hsToken).ConfigureAwait(false);
                    _options.PacketTap?.OnPacket(HvRdpPacketDirection.Inbound, HvRdpPacketLayer.Transport, "X224_CC", x224RespFrame.Span);

                    if (!X224Negotiation.TryParseConnectionConfirm(x224RespFrame.Span, out X224ConnectionConfirmResult x224Res))
                        throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Malformed inner X.224 Connection Confirm PDU.");

                    if (!x224Res.IsSuccess)
                    {
                        throw new HvRdpProtocolException(
                            HvRdpErrorCode.SecurityLayerFailed,
                            $"Guest RDP server rejected inner X.224 negotiation with failure code 0x{x224Res.FailureCode:X8}.");
                    }

                    selectedProtocol = x224Res.SelectedProtocol;
                    if (selectedProtocol == RdpNegotiationProtocols.ProtocolSsl)
                    {
                        recvState.EnsureNoUnreadBytesBeforeTlsUpgrade();
                        await transport.UpgradeInnerTlsAsync(hsToken).ConfigureAwait(false);
                    }

                    // T.125 MCS Connect-Initial + T.124 GCC Conference Create Request
                    byte[] gccReq = GccConference.BuildConferenceCreateRequest(
                        _connectionOptions.Width,
                        _connectionOptions.Height,
                        _connectionOptions.DesktopScale,
                        selectedProtocol,
                        _options.EnhancedMode,
                        staticMux.GetDefinitions());
                    byte[] mcsConnectInitial = McsSession.BuildConnectInitialTpkt(gccReq);
                    _options.PacketTap?.OnPacket(HvRdpPacketDirection.Outbound, HvRdpPacketLayer.Transport, "MCS_CONNECT_INITIAL", mcsConnectInitial);
                    await transport.WriteAsync(mcsConnectInitial, hsToken).ConfigureAwait(false);

                    ReadOnlyMemory<byte> mcsConnectResp = await recvState.ReadNextPduAsync(transport, expectTpktOnly: true, hsToken).ConfigureAwait(false);
                    _options.PacketTap?.OnPacket(HvRdpPacketDirection.Inbound, HvRdpPacketLayer.Transport, "MCS_CONNECT_RESPONSE", mcsConnectResp.Span);

                    if (!McsSession.TryParseConnectResponseTpkt(mcsConnectResp.Span, out ServerGccConferenceInfo gccResp))
                        throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Failed to parse MCS Connect-Response / GCC ConferenceCreateResponse.");

                    ioChannelId = gccResp.IoChannelId;
                    messageChannelId = gccResp.MessageChannelId;
                    _activeIoChannelId = ioChannelId;
                    _activeMessageChannelId = messageChannelId;
                    staticMux.BindServerChannelIds(gccResp.StaticChannelIds);

                    // MCS Erect Domain + Attach User
                    await transport.WriteAsync(McsSession.BuildErectDomainRequestTpkt(), hsToken).ConfigureAwait(false);
                    await transport.WriteAsync(McsSession.BuildAttachUserRequestTpkt(), hsToken).ConfigureAwait(false);

                    ReadOnlyMemory<byte> attachConfirm = await recvState.ReadNextPduAsync(transport, expectTpktOnly: true, hsToken).ConfigureAwait(false);
                    if (!McsSession.TryParseAttachUserConfirmTpkt(attachConfirm.Span, out userChannelId))
                        throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Failed to parse MCS AttachUserConfirm.");
                    _activeUserChannelId = userChannelId;

                    if (!gccResp.SkipChannelJoinSupported)
                    {
                        await JoinMcsChannelAsync(transport, recvState, userChannelId, userChannelId, hsToken).ConfigureAwait(false);
                        await JoinMcsChannelAsync(transport, recvState, userChannelId, ioChannelId, hsToken).ConfigureAwait(false);
                        foreach (ushort chId in gccResp.StaticChannelIds)
                        {
                            if (chId != 0 && chId != ioChannelId && chId != userChannelId)
                                await JoinMcsChannelAsync(transport, recvState, userChannelId, chId, hsToken).ConfigureAwait(false);
                        }
                        if (messageChannelId != 0 &&
                            messageChannelId != ioChannelId &&
                            messageChannelId != userChannelId &&
                            Array.IndexOf(gccResp.StaticChannelIds, messageChannelId) < 0)
                        {
                            await JoinMcsChannelAsync(transport, recvState, userChannelId, messageChannelId, hsToken).ConfigureAwait(false);
                        }
                    }

                    if (selectedProtocol == RdpNegotiationProtocols.ProtocolRdp &&
                        (gccResp.EncryptionLevel != 0 || gccResp.EncryptionMethod != 0))
                    {
                        securityLayer = StandardRdpSecurity.CreateClientHandshake(
                            gccResp.EncryptionMethod,
                            gccResp.EncryptionLevel,
                            gccResp.ServerRandom,
                            gccResp.ServerCertificateBlob,
                            out byte[] secExchangePayload);
                        byte[] secExchangeTpkt = McsSession.BuildSendDataRequestTpkt(userChannelId, ioChannelId, secExchangePayload);
                        _options.PacketTap?.OnPacket(HvRdpPacketDirection.Outbound, HvRdpPacketLayer.Transport, "SEC_EXCHANGE", secExchangePayload);
                        await transport.WriteAsync(secExchangeTpkt, hsToken).ConfigureAwait(false);
                    }

                    // Send Client Info PDU (strictly empty domain/user/password)
                    byte[] clientInfoPayload = RdpActivationAndPdu.BuildClientInfoMcsPayload(_options, securityLayer);
                    await transport.WriteAsync(McsSession.BuildSendDataRequestTpkt(userChannelId, ioChannelId, clientInfoPayload), hsToken).ConfigureAwait(false);

                    // Await Licensing + Connect-Time Auto-Detect + Demand Active PDU
                    var fastPath = new FastPathCodec();
                    var updateBridge = new FastPathUpdateBridge(this);
                    demandInfo = await WaitForDemandActiveAsync(
                        transport,
                        recvState,
                        staticMux,
                        fastPath,
                        updateBridge,
                        autoDetect,
                        userChannelId,
                        ioChannelId,
                        messageChannelId,
                        securityLayer,
                        hsToken,
                        gccResp.ServerCertificateBlob).ConfigureAwait(false);

                    shareId = demandInfo.ShareId;
                    Volatile.Write(ref _activeShareId, shareId);
                    _activeSecurityLayer = securityLayer;
                    await SendActivationFinalizationAsync(transport, demandInfo, userChannelId, ioChannelId, securityLayer, hsToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (handshakeTimeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
                {
                    throw new HvRdpProtocolException(
                        HvRdpErrorCode.Timeout,
                        $"RDP handshake with VMMS timed out after {_options.ConnectTimeout.TotalSeconds:F1}s.");
                }
            }

            ApplyActivation(demandInfo);
            OnConnectedInternal(new HvRdpConnectedInfo(
                EnhancedMode: _options.EnhancedMode,
                SupportsUnicodeInput: FastInputAvailable && _options.EnhancedMode && demandInfo.ServerSupportsUnicodeInput,
                SupportsRelativePointer: FastInputAvailable && _options.EnhancedMode && demandInfo.ServerSupportsRelativePointer,
                SelectedProtocol: selectedProtocol));

            return await RunActiveConnectionAsync(transport, recvState, staticMux, autoDetect,
                userChannelId, ioChannelId, messageChannelId, shareId, securityLayer, runtimeCts).ConfigureAwait(false);
        }
        finally
        {
            // Closing drdynvc calls RdpgfxChannel.OnClose, which releases the
            // surface decoders before the outer session is disposed.
            if (CurrentGraphics is { IsHardwareD3D11: true }) await GetGraphicsWorker();
            try { staticMux?.DisconnectAll(); } catch { }
            try { fbrChannel?.Dispose(); } catch { }
            _activeTransport = null;
            lock (_stopEventGate)
            {
                _nativeStopEvent = 0;
                _ = CloseKernelHandle(stopEvent);
            }
        }

        static unsafe nint unsafeCreateManualResetEvent()
        {
            nint h = CreateKernelEventW(null, true, false, null);
            if (h == 0)
                throw new OutOfMemoryException("CreateEventW failed for session stop handle.");
            return h;
        }
    }

    private async Task<bool> RunActiveConnectionAsync(VmConnectTransport transport, TransportReadBuffer recvState,
        StaticChannelMux staticMux, RdpAutoDetect autoDetect, ushort userChannelId, ushort ioChannelId,
        ushort messageChannelId, uint shareId, IRdpSecurityLayer? securityLayer, CancellationTokenSource runtimeCts)
    {
        // Drain any cursor/frame queued during handshake before entering steady state
        SignalDispatcher();

        // Phase 2: 3-Loop Active Session Architecture
        var inboundTask = RunInboundLoopAsync(
            transport,
            recvState,
            staticMux,
            autoDetect,
            userChannelId,
            ioChannelId,
            messageChannelId,
            shareId,
            securityLayer,
            runtimeCts);

        var outboundTask = RunOutboundLoopAsync(
            transport,
            userChannelId,
            securityLayer,
            runtimeCts.Token);

        var dispatcherTask = RunDispatcherLoopAsync(runtimeCts.Token);

        Task completed = await Task.WhenAny(inboundTask, outboundTask, dispatcherTask).ConfigureAwait(false);
        runtimeCts.Cancel();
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
        if (Volatile.Read(ref _rehandshake) != 0) return false;
        await completed.ConfigureAwait(false);

        return completed == inboundTask && await inboundTask.ConfigureAwait(false);
    }

    private void EnqueueRawStaticChannelWrite(ushort channelId, byte[] packet)
        => EnqueueStaticWrite(channelId, packet, 0);

    private void EnqueueStaticWrite(ushort channelId, byte[] packet, uint fragmentation)
    {
        if (!_inputQueue.TryEnqueue(new OutboundCommand
        {
            Kind = OutboundCommandKind.RawChannelWrite,
            ChannelId = channelId,
            Payload = packet,
            AuxA = fragmentation,
        }) && Volatile.Read(ref _disposed) == 0)
            throw new HvRdpProtocolException(HvRdpErrorCode.QuotaExceeded, "Static channel send queue is full.");
    }

    internal static async Task JoinMcsChannelAsync(
        VmConnectTransport transport,
        TransportReadBuffer recvState,
        ushort userChannelId,
        ushort targetChannelId,
        CancellationToken cancellationToken)
    {
        byte[] joinReq = McsSession.BuildChannelJoinRequestTpkt(userChannelId, targetChannelId);
        await transport.WriteAsync(joinReq, cancellationToken).ConfigureAwait(false);

        ReadOnlyMemory<byte> joinResp = await recvState.ReadNextPduAsync(transport, expectTpktOnly: true, cancellationToken).ConfigureAwait(false);
        if (!McsSession.TryParseChannelJoinConfirmTpkt(joinResp.Span, out ushort confirmedId) || confirmedId != targetChannelId)
        {
            throw new HvRdpProtocolException(
                HvRdpErrorCode.ProtocolViolation,
                $"MCS ChannelJoinConfirm failed for channel {targetChannelId}.");
        }
    }

    internal async Task<DemandActiveInfo> WaitForDemandActiveAsync(
        VmConnectTransport transport,
        TransportReadBuffer recvState,
        StaticChannelMux staticMux,
        FastPathCodec fastPath,
        IFastPathUpdateSink updateBridge,
        RdpAutoDetect autoDetect,
        ushort userChannelId,
        ushort ioChannelId,
        ushort messageChannelId,
        IRdpSecurityLayer? securityLayer,
        CancellationToken cancellationToken,
        ReadOnlyMemory<byte> fallbackServerCertificateBlob = default)
    {
        var slowBatch = new List<ParsedSlowPathPdu>(4);
        var licensing = new RdpClientLicensing(fallbackServerCertificateBlob.Span);
        bool licensingCompleted = false;
        while (true)
        {
            var (header, frame) = await recvState.ReadNextFramedPduAsync(transport, cancellationToken).ConfigureAwait(false);
            autoDetect.RecordInboundFrameBytes(frame.Length);

            if (header.Kind == FramedPduKind.FastPath)
            {
                _options.PacketTap?.OnPacket(HvRdpPacketDirection.Inbound, HvRdpPacketLayer.FastPath, "FASTPATH", frame.Span);
                fastPath.ProcessFastPathOutputFrame(frame, header.HeaderLength, securityLayer, updateBridge);
                continue;
            }

            if (!McsSession.TryInspectDomainPduTpkt(frame, out McsDomainPduType mcsType, out McsSendDataIndication sendData, out ushort discReason))
                throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Malformed MCS Domain PDU while awaiting Demand Active.");

            if (mcsType == McsDomainPduType.DisconnectProviderUltimatum)
            {
                throw new HvRdpProtocolException(
                    HvRdpErrorCode.ProtocolViolation,
                    $"VMMS/guest disconnected with MCS DisconnectProviderUltimatum (reason={discReason}) before Demand Active.");
            }

            if (mcsType != McsDomainPduType.SendDataIndication)
                continue;

            if (messageChannelId != 0 && sendData.ChannelId == messageChannelId)
            {
                _options.PacketTap?.OnPacket(HvRdpPacketDirection.Inbound, HvRdpPacketLayer.Transport, "MCS_MSGCHANNEL", sendData.Payload.Span);
                if (!autoDetect.TryProcessMessageChannelPayload(sendData.Payload.Span, securityLayer, (ulong)Environment.TickCount64, out byte[]? autoRsp))
                    throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Malformed Auto-Detect / MessageChannel PDU during handshake.");

                if (autoRsp is not null)
                {
                    _options.PacketTap?.OnPacket(HvRdpPacketDirection.Outbound, HvRdpPacketLayer.Transport, "AUTODETECT_RSP", autoRsp);
                    await transport.WriteMcsSendDataAsync(userChannelId, messageChannelId, RdpActivationAndPdu.SecAutodetectRsp, autoRsp, securityLayer, cancellationToken).ConfigureAwait(false);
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
                expectBasicSecurityHeader: !licensingCompleted,
                securityLayer,
                out bool isLicensing,
                slowBatch))
            {
                throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Malformed RDP Slow-Path PDU before Demand Active.");
            }

            if (isLicensing)
            {
                if (slowBatch.Count == 0 || slowBatch[0].Kind != SlowPathDataPduKind.Licensing)
                    throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Malformed RDP Licensing PDU before Demand Active.");

                if (!licensing.TryProcessServerPacket(slowBatch[0].UpdatePayload.Span, out byte[]? licRsp, out bool licDone))
                {
                    throw new HvRdpProtocolException(
                        HvRdpErrorCode.SecurityLayerFailed,
                        "RDP client licensing handshake ([MS-RDPELE]) failed or was aborted by server.");
                }

                if (licRsp is not null)
                {
                    ushort outLicFlags = securityLayer is { IsEncrypted: true }
                        ? (ushort)(RdpActivationAndPdu.SecLicensePkt | RdpActivationAndPdu.SecLicenseEncryptCs)
                        : RdpActivationAndPdu.SecLicensePkt;
                    _options.PacketTap?.OnPacket(HvRdpPacketDirection.Outbound, HvRdpPacketLayer.Transport, "LICENSE_RSP", licRsp);
                    await transport.WriteMcsSendDataAsync(userChannelId, ioChannelId, outLicFlags, licRsp, securityLayer, cancellationToken).ConfigureAwait(false);
                }

                if (licDone)
                    licensingCompleted = true;
                continue;
            }

            foreach (ParsedSlowPathPdu slowPdu in slowBatch)
            {
                if (slowPdu.Kind == SlowPathDataPduKind.SetErrorInfo && slowPdu.ErrorInfoCode != 0)
                    Volatile.Write(ref _lastServerErrorInfo, slowPdu.ErrorInfoCode);

                if (slowPdu.Kind == SlowPathDataPduKind.AutoDetectRequest)
                {
                    if (!autoDetect.TryProcessRequestPdu(slowPdu.UpdatePayload.Span, (ulong)Environment.TickCount64, out byte[]? autoRsp))
                        throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Malformed Slow-Path Auto-Detect Request PDU before Demand Active.");

                    if (autoRsp is not null)
                    {
                        ushort targetCh = messageChannelId != 0 ? messageChannelId : ioChannelId;
                        _options.PacketTap?.OnPacket(HvRdpPacketDirection.Outbound, HvRdpPacketLayer.Transport, "AUTODETECT_RSP", autoRsp);
                        await transport.WriteMcsSendDataAsync(userChannelId, targetCh, RdpActivationAndPdu.SecAutodetectRsp, autoRsp, securityLayer, cancellationToken).ConfigureAwait(false);
                    }
                    continue;
                }

                if (slowPdu.Kind == SlowPathDataPduKind.AutoDetectResponse)
                {
                    if (!autoDetect.TryProcessResponsePdu(slowPdu.UpdatePayload.Span))
                        throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Malformed Slow-Path Auto-Detect Response PDU before Demand Active.");
                    continue;
                }

                if (slowPdu.Kind == SlowPathDataPduKind.DemandActive)
                    return slowPdu.DemandActive;
            }
        }
    }

    private async Task SendActivationFinalizationAsync(
        VmConnectTransport transport,
        DemandActiveInfo demand,
        ushort userChannelId,
        ushort ioChannelId,
        IRdpSecurityLayer? securityLayer,
        CancellationToken cancellationToken)
    {
        byte[] confirm = RdpActivationAndPdu.BuildConfirmActiveMcsPayload(demand, userChannelId, _connectionOptions, securityLayer, wrapWithSecurityLayer: false);
        await transport.WriteMcsSendDataAsync(userChannelId, ioChannelId, 0, confirm, securityLayer, cancellationToken).ConfigureAwait(false);

        byte[] sync = RdpActivationAndPdu.BuildSynchronizeMcsPayload(demand.ShareId, userChannelId, securityLayer: null);
        await transport.WriteMcsSendDataAsync(userChannelId, ioChannelId, 0, sync, securityLayer, cancellationToken).ConfigureAwait(false);

        byte[] coop = RdpActivationAndPdu.BuildControlMcsPayload(demand.ShareId, userChannelId, action: 0x0004, securityLayer: null);
        await transport.WriteMcsSendDataAsync(userChannelId, ioChannelId, 0, coop, securityLayer, cancellationToken).ConfigureAwait(false);

        byte[] reqCtrl = RdpActivationAndPdu.BuildControlMcsPayload(demand.ShareId, userChannelId, action: 0x0001, securityLayer: null);
        await transport.WriteMcsSendDataAsync(userChannelId, ioChannelId, 0, reqCtrl, securityLayer, cancellationToken).ConfigureAwait(false);

        byte[] fontList = RdpActivationAndPdu.BuildFontListMcsPayload(demand.ShareId, userChannelId, securityLayer: null);
        await transport.WriteMcsSendDataAsync(userChannelId, ioChannelId, 0, fontList, securityLayer, cancellationToken).ConfigureAwait(false);
    }

}

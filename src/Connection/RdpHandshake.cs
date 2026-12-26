using HvRDP.Protocol;
using HvRDP.Security;

namespace HvRDP.Transport;

internal static class RdpHandshake
{
    internal static async Task<HvRdpConnectedInfo> ActivateAsync(ConnectionRun run, InboundRouter router,
        IFastPathUpdateSink updates, bool connectVmms, CancellationToken cancellationToken)
    {
        var options = run.Options;
        var transport = run.Transport;
        var recvState = run.Reader;
        var staticMux = run.Channels;
        IRdpSecurityLayer? securityLayer = null;
        ushort userChannelId, ioChannelId, messageChannelId;
        uint selectedProtocol;
        DemandActiveInfo demandInfo;

        // Bound the connection and activation handshake with a single timeout.
        using (var handshakeTimeoutCts = new CancellationTokenSource(options.ConnectTimeout))
        using (var handshakeCts = CancellationTokenSource.CreateLinkedTokenSource(run.Lifetime.Token, handshakeTimeoutCts.Token))
        {
            CancellationToken hsToken = handshakeCts.Token;
            try
            {
                if (connectVmms)
                {
                    await transport.ConnectAndUpgradeTlsAsync(options.VmId, options.EnhancedMode, options.PacketTap, hsToken).ConfigureAwait(false);
                    using var credSsp = new CredSspClient();
                    await credSsp.AuthenticateAsync(transport, options.PacketTap, hsToken).ConfigureAwait(false);
                }

                // Inner X.224 Connection Request (strictly no PROTOCOL_HYBRID_EX over VMMS)
                byte[] x224Req = X224Negotiation.BuildConnectionRequest(
                    RdpNegotiationProtocols.ProtocolHybrid | RdpNegotiationProtocols.ProtocolSsl);
                options.PacketTap?.OnPacket(HvRdpPacketDirection.Outbound, HvRdpPacketLayer.Transport, "X224_CR", x224Req);
                await transport.WriteAsync(x224Req, hsToken).ConfigureAwait(false);

                ReadOnlyMemory<byte> x224RespFrame = await recvState.ReadNextPduAsync(transport, expectTpktOnly: true, hsToken).ConfigureAwait(false);
                options.PacketTap?.OnPacket(HvRdpPacketDirection.Inbound, HvRdpPacketLayer.Transport, "X224_CC", x224RespFrame.Span);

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
                    run.Options.Width,
                    run.Options.Height,
                    run.Options.DesktopScale,
                    selectedProtocol,
                    options.EnhancedMode,
                    staticMux.GetDefinitions());
                byte[] mcsConnectInitial = McsSession.BuildConnectInitialTpkt(gccReq);
                options.PacketTap?.OnPacket(HvRdpPacketDirection.Outbound, HvRdpPacketLayer.Transport, "MCS_CONNECT_INITIAL", mcsConnectInitial);
                await transport.WriteAsync(mcsConnectInitial, hsToken).ConfigureAwait(false);

                ReadOnlyMemory<byte> mcsConnectResp = await recvState.ReadNextPduAsync(transport, expectTpktOnly: true, hsToken).ConfigureAwait(false);
                options.PacketTap?.OnPacket(HvRdpPacketDirection.Inbound, HvRdpPacketLayer.Transport, "MCS_CONNECT_RESPONSE", mcsConnectResp.Span);

                if (!McsSession.TryParseConnectResponseTpkt(mcsConnectResp.Span, out ServerGccConferenceInfo gccResp))
                    throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Failed to parse MCS Connect-Response / GCC ConferenceCreateResponse.");

                ioChannelId = gccResp.IoChannelId;
                messageChannelId = gccResp.MessageChannelId;
                run.IoId = ioChannelId;
                run.MessageId = messageChannelId;
                staticMux.BindServerChannelIds(gccResp.StaticChannelIds);

                // MCS Erect Domain + Attach User
                await transport.WriteAsync(McsSession.BuildErectDomainRequestTpkt(), hsToken).ConfigureAwait(false);
                await transport.WriteAsync(McsSession.BuildAttachUserRequestTpkt(), hsToken).ConfigureAwait(false);

                ReadOnlyMemory<byte> attachConfirm = await recvState.ReadNextPduAsync(transport, expectTpktOnly: true, hsToken).ConfigureAwait(false);
                if (!McsSession.TryParseAttachUserConfirmTpkt(attachConfirm.Span, out userChannelId))
                    throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Failed to parse MCS AttachUserConfirm.");
                run.UserId = userChannelId;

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
                    options.PacketTap?.OnPacket(HvRdpPacketDirection.Outbound, HvRdpPacketLayer.Transport, "SEC_EXCHANGE", secExchangePayload);
                    await transport.WriteAsync(secExchangeTpkt, hsToken).ConfigureAwait(false);
                }

                run.Security = securityLayer;
                await run.Writer.WriteClientInfoAsync(userChannelId, ioChannelId, options, securityLayer, hsToken).ConfigureAwait(false);
                demandInfo = await router.WaitForDemandActiveAsync(updates, hsToken,
                    gccResp.ServerCertificateBlob).ConfigureAwait(false);
                Volatile.Write(ref run.ShareId, demandInfo.ShareId);
                await SendActivationFinalizationAsync(run.Options, transport, demandInfo, userChannelId, ioChannelId, securityLayer, hsToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (handshakeTimeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                throw new HvRdpProtocolException(
                    HvRdpErrorCode.Timeout,
                    $"RDP handshake with VMMS timed out after {options.ConnectTimeout.TotalSeconds:F1}s.");
            }
        }

        run.Activate(demandInfo);
        bool enhancedInput = options.EnhancedMode && run.InputFlags != 0;
        return new(options.EnhancedMode, enhancedInput && demandInfo.ServerSupportsUnicodeInput,
            enhancedInput && demandInfo.ServerSupportsRelativePointer, selectedProtocol);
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

    internal static async Task SendActivationFinalizationAsync(HvRdpSessionOptions options,
        VmConnectTransport transport,
        DemandActiveInfo demand,
        ushort userChannelId,
        ushort ioChannelId,
        IRdpSecurityLayer? securityLayer,
        CancellationToken cancellationToken)
    {
        byte[] confirm = RdpActivationAndPdu.BuildConfirmActiveMcsPayload(demand, userChannelId, options, securityLayer, wrapWithSecurityLayer: false);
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

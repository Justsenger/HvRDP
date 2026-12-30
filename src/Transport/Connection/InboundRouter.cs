using System.Runtime.CompilerServices;
using HvRDP.Graphics;
using HvRDP.Protocol;

namespace HvRDP.Transport;

// Handshake and steady state alternate on the same reader. Payload slices expire on the next read.
internal sealed class InboundRouter(ConnectionRun run, Func<ushort, GraphicsReceiveThread?> graphicsReceiver,
    Action signalDispatcher)
{
    private readonly List<ParsedSlowPathPdu> _slowBatch = new(4);
    // Reserve 18 bytes ahead of the response for an optional Share Data header.
    private readonly byte[] _response = new byte[18 + 14];
    private bool _licensing;

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<bool> ReadBatchAsync(
        FastPathCodec fastPath, IFastPathUpdateSink updateBridge,
        bool activating, bool expectHeader, CancellationToken token)
    {
        while (true)
        {
            var (header, frame) = activating
                ? await run.Reader.ReadNextFramedPduAsync(run.Transport, token).ConfigureAwait(false)
                : await run.Reader.ReadFrameAsync(run.Transport, token).ConfigureAwait(false);
            if (frame.IsEmpty) return false;
            run.AutoDetect.RecordInboundFrameBytes(frame.Length);

            if (header.Kind == FramedPduKind.FastPath)
            {
                run.Options.PacketTap?.OnPacket(HvRdpPacketDirection.Inbound, HvRdpPacketLayer.FastPath, "FASTPATH", frame.Span);
                fastPath.ProcessFastPathOutputFrame(frame, header.HeaderLength, run.Security, updateBridge);
                continue;
            }

            if (!McsSession.TryInspectDomainPduTpkt(frame, out McsDomainPduType mcsType, out McsSendDataIndication sendData, out ushort discReason))
                throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Malformed MCS Domain PDU.");

            if (mcsType == McsDomainPduType.DisconnectProviderUltimatum)
            {
                if (activating)
                    throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation,
                        $"MCS disconnect before Demand Active (reason={discReason}).");
                return false;
            }

            if (mcsType != McsDomainPduType.SendDataIndication)
                continue;

            if (run.MessageId != 0 && sendData.ChannelId == run.MessageId)
            {
                run.Options.PacketTap?.OnPacket(HvRdpPacketDirection.Inbound, HvRdpPacketLayer.Transport, "MCS_MSGCHANNEL", sendData.Payload.Span);
                if (!run.AutoDetect.TryProcessMessageChannelPayload(sendData.Payload.Span, run.Security, (ulong)Environment.TickCount64, _response.AsSpan(18), out int responseLength))
                    throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Malformed Auto-Detect / MessageChannel PDU.");

                if (responseLength != 0)
                {
                    var autoRsp = _response.AsMemory(18, responseLength);
                    run.Options.PacketTap?.OnPacket(HvRdpPacketDirection.Outbound, HvRdpPacketLayer.Transport, "AUTODETECT_RSP", autoRsp.Span);
                    await run.Writer.WriteMcsSendDataAsync(run.UserId, run.MessageId, RdpActivationAndPdu.SecAutodetectRsp, autoRsp, run.Security, token).ConfigureAwait(false);
                }
                continue;
            }

            if (sendData.ChannelId != run.IoId)
            {
                if (graphicsReceiver(sendData.ChannelId) is { } receiver)
                    await receiver;
                _ = run.Channels.TryProcessChannelData(sendData.ChannelId, sendData.Payload.Span, run.Security);
                continue;
            }

            run.Options.PacketTap?.OnPacket(HvRdpPacketDirection.Inbound, HvRdpPacketLayer.Transport, "SLOWPATH_IO", sendData.Payload.Span);

            if (!RdpActivationAndPdu.TryParseSlowPathIoPayloads(
                sendData.Payload,
                expectBasicSecurityHeader: expectHeader,
                run.Security,
                out _licensing,
                _slowBatch))
            {
                throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Malformed Slow-Path Share Data PDU.");
            }

            return true;
        }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask HandleAutoDetectAsync(ParsedSlowPathPdu slowPdu,
        uint currentShareId, CancellationToken token)
    {
        if (slowPdu.Kind == SlowPathDataPduKind.AutoDetectRequest)
        {
            if (!run.AutoDetect.TryProcessRequestPdu(slowPdu.UpdatePayload.Span, (ulong)Environment.TickCount64, _response.AsSpan(18), out int responseLength))
                throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Malformed Slow-Path Auto-Detect Request PDU.");

            if (responseLength != 0)
            {
                var autoRsp = _response.AsMemory(18, responseLength);
                run.Options.PacketTap?.OnPacket(HvRdpPacketDirection.Outbound, HvRdpPacketLayer.Transport, "AUTODETECT_RSP", autoRsp.Span);
                if (run.MessageId != 0)
                {
                    await run.Writer.WriteMcsSendDataAsync(run.UserId, run.MessageId, RdpActivationAndPdu.SecAutodetectRsp, autoRsp, run.Security, token).ConfigureAwait(false);
                }
                else if (currentShareId != 0)
                {
                    int size = RdpActivationAndPdu.WriteAutoDetectResponse(currentShareId, run.UserId, autoRsp.Span, _response);
                    await run.Writer.WriteMcsSendDataAsync(run.UserId, run.IoId, 0, _response.AsMemory(0, size), run.Security, token).ConfigureAwait(false);
                }
                else
                {
                    await run.Writer.WriteMcsSendDataAsync(run.UserId, run.IoId, RdpActivationAndPdu.SecAutodetectRsp, autoRsp, run.Security, token).ConfigureAwait(false);
                }
            }
        }
        else
        {
            if (!run.AutoDetect.TryProcessResponsePdu(slowPdu.UpdatePayload.Span))
                throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Malformed Slow-Path Auto-Detect Response PDU.");
        }
    }

    internal async Task<DemandActiveInfo> WaitForDemandActiveAsync(
        IFastPathUpdateSink updateBridge,
        CancellationToken cancellationToken,
        ReadOnlyMemory<byte> fallbackServerCertificateBlob = default)
    {
        var fastPath = new FastPathCodec();
        var licensing = new RdpClientLicensing(fallbackServerCertificateBlob.Span);
        bool licensingCompleted = false;
        while (true)
        {
            if (!await ReadBatchAsync(fastPath, updateBridge, true, !licensingCompleted, cancellationToken).ConfigureAwait(false))
                throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "EOF before Demand Active.");
            if (_licensing)
            {
                if (_slowBatch.Count == 0 || _slowBatch[0].Kind != SlowPathDataPduKind.Licensing)
                    throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Malformed RDP Licensing PDU before Demand Active.");

                if (!licensing.TryProcessServerPacket(_slowBatch[0].UpdatePayload.Span, out byte[]? licRsp, out bool licDone))
                {
                    throw new HvRdpProtocolException(
                        HvRdpErrorCode.SecurityLayerFailed,
                        "RDP client licensing handshake ([MS-RDPELE]) failed or was aborted by server.");
                }

                if (licRsp is not null)
                {
                    ushort outLicFlags = run.Security is { IsEncrypted: true }
                        ? (ushort)(RdpActivationAndPdu.SecLicensePkt | RdpActivationAndPdu.SecLicenseEncryptCs)
                        : RdpActivationAndPdu.SecLicensePkt;
                    run.Options.PacketTap?.OnPacket(HvRdpPacketDirection.Outbound, HvRdpPacketLayer.Transport, "LICENSE_RSP", licRsp);
                    await run.Writer.WriteMcsSendDataAsync(run.UserId, run.IoId, outLicFlags, licRsp, run.Security, cancellationToken).ConfigureAwait(false);
                }

                if (licDone)
                    licensingCompleted = true;
                continue;
            }

            foreach (ParsedSlowPathPdu slowPdu in _slowBatch)
            {
                if (slowPdu.Kind == SlowPathDataPduKind.SetErrorInfo && slowPdu.ErrorInfoCode != 0)
                    Volatile.Write(ref run.LastError, slowPdu.ErrorInfoCode);

                if (slowPdu.Kind is SlowPathDataPduKind.AutoDetectRequest or SlowPathDataPduKind.AutoDetectResponse)
                {
                    await HandleAutoDetectAsync(slowPdu, 0, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                if (slowPdu.Kind == SlowPathDataPduKind.DemandActive)
                    return slowPdu.DemandActive;
            }
        }
    }

    internal async Task<bool> ReceiveAsync(IFastPathUpdateSink updateBridge)
    {
        var token = run.Lifetime.Token;
        bool graphicsFailure = false;
        uint currentShareId = run.ShareId;
        var fastPath = new FastPathCodec();

        while (!token.IsCancellationRequested)
        {
            try
            {
                if (!await ReadBatchAsync(fastPath, updateBridge, false, false, token).ConfigureAwait(false))
                    return graphicsFailure;
            }
            catch (IOException) when (graphicsFailure && !token.IsCancellationRequested)
            {
                return true;
            }
            if (_licensing) continue;
            foreach (var slowPdu in _slowBatch)
            {
                switch (slowPdu.Kind)
                {
                    case SlowPathDataPduKind.DeactivateAll:
                        Volatile.Write(ref run.ShareDeactivated, 1);
                        run.SetInputFlags(0);
                        updateBridge.ResetFrame();
                        fastPath.Reset();
                        break;

                    case SlowPathDataPduKind.DemandActive:
                        currentShareId = slowPdu.DemandActive.ShareId;
                        Volatile.Write(ref run.ShareDeactivated, 1);
                        Volatile.Write(ref run.ShareId, currentShareId);
                        run.SetInputFlags(0);
                        updateBridge.ResetFrame();
                        await run.SendActivationFinalizationAsync(slowPdu.DemandActive, token).ConfigureAwait(false);
                        run.Activate(slowPdu.DemandActive);
                        break;

                    case SlowPathDataPduKind.SaveSessionInfo:
                        // INFOTYPE_LOGON (0), INFOTYPE_LOGON_LONG (1), INFOTYPE_LOGON_PLAINNOTIFY (2)
                        if (slowPdu.SaveSessionInfoType <= 2u)
                        {
                            Interlocked.CompareExchange(ref run.LoginPending, 1, 0);
                            signalDispatcher();
                        }
                        break;

                    case SlowPathDataPduKind.SetErrorInfo:
                        graphicsFailure = slowPdu.ErrorInfoCode == 0x0000112Fu;
                        if (slowPdu.ErrorInfoCode != 0)
                            Volatile.Write(ref run.LastError, slowPdu.ErrorInfoCode);
                        break;

                    case SlowPathDataPduKind.Update:
                        fastPath.ProcessSlowPathUpdatePayload(slowPdu.UpdatePayload, updateBridge);
                        break;

                    case SlowPathDataPduKind.AutoDetectRequest:
                    case SlowPathDataPduKind.AutoDetectResponse:
                        await HandleAutoDetectAsync(slowPdu, currentShareId, token).ConfigureAwait(false);
                        break;
                }
            }
        }
        return false;
    }
}

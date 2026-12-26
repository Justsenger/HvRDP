using HvRDP.Transport;

namespace HvRDP.Security;

internal sealed unsafe partial class CredSspClient
{
    internal static async Task AuthenticateTransportAsync(
        VmConnectTransport transport,
        IHvRdpPacketTap? packetTap,
        CancellationToken cancellationToken)
    {
        if (transport.HasLiveIoWorkers)
        {
            byte[] serverPublicKey = transport.ServerPublicKey.ToArray();
            _ = await transport.RunOnWriteWorkerAsync(stream =>
            {
                using var credSsp = new CredSspClient();
                credSsp.AuthenticateSync(stream, serverPublicKey, packetTap, cancellationToken);
                return 0;
            }, cancellationToken).ConfigureAwait(false);
            return;
        }

        using var fallback = new CredSspClient();
        await fallback.AuthenticateAsync(transport, packetTap, cancellationToken).ConfigureAwait(false);
    }

    internal void AuthenticateSync(
        Stream stream,
        ReadOnlySpan<byte> serverPublicKey,
        IHvRdpPacketTap? packetTap,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        AcquireCredentials();

        byte[] clientNonce = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
        byte[] recvScratch = new byte[CredSspMaxPduBytes];
        int recvBuffered = 0;

        const string targetSpn = "Microsoft Virtual Console Service/127.0.0.1";
        byte[]? incomingNegoToken = null;
        int peerVersion = ClientProtocolVersion;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int iscStatus = StepInitializeSecurityContext(targetSpn, incomingNegoToken, out byte[]? outgoingNegoToken);

            if (iscStatus == SecIContinueNeeded)
            {
                if (outgoingNegoToken is null || outgoingNegoToken.Length == 0)
                    throw new HvRdpProtocolException(HvRdpErrorCode.CredSspAuthenticationFailed, "SSPI returned SEC_I_CONTINUE_NEEDED with an empty Negotiate token.");

                byte[] reqBytes = EncodeTsRequest(ClientProtocolVersion, outgoingNegoToken, null, null, clientNonce);
                packetTap?.OnPacket(HvRdpPacketDirection.Outbound, HvRdpPacketLayer.Transport, "CREDSSP_TSREQUEST", reqBytes);
                stream.Write(reqBytes);
                stream.Flush();

                (TsRequestMessage serverMsg, recvBuffered) = ReadTsRequestSync(stream, recvScratch, recvBuffered, packetTap, cancellationToken);
                if (serverMsg.ErrorCode is uint ntStatus)
                    throw new HvRdpProtocolException(HvRdpErrorCode.CredSspAuthenticationFailed, $"VMMS CredSSP rejected authentication with NTSTATUS 0x{ntStatus:X8}.");

                peerVersion = serverMsg.Version;
                if (serverMsg.NegoToken is null || serverMsg.NegoToken.Length == 0)
                    throw new HvRdpProtocolException(HvRdpErrorCode.CredSspAuthenticationFailed, "VMMS CredSSP response omitted negoTokens while authentication is in progress.");
                incomingNegoToken = serverMsg.NegoToken;
                continue;
            }

            if (iscStatus != SecEOk)
                throw new HvRdpProtocolException(HvRdpErrorCode.CredSspAuthenticationFailed, $"InitializeSecurityContextW('{targetSpn}') failed with SSPI status 0x{(uint)iscStatus:X8}.");

            QuerySizes();

            byte[] encryptedPubKeyAuth = EncryptBlob(BuildClientPubKeyBindingPlaintext(peerVersion, clientNonce, serverPublicKey));
            byte[] pubKeyReqBytes = EncodeTsRequest(ClientProtocolVersion, outgoingNegoToken is { Length: > 0 } ? outgoingNegoToken : null, null, encryptedPubKeyAuth, peerVersion >= 5 ? clientNonce : null);

            packetTap?.OnPacket(HvRdpPacketDirection.Outbound, HvRdpPacketLayer.Transport, "CREDSSP_PUBKEYAUTH", pubKeyReqBytes);
            stream.Write(pubKeyReqBytes);
            stream.Flush();

            (TsRequestMessage pubKeyReply, recvBuffered) = ReadTsRequestSync(stream, recvScratch, recvBuffered, packetTap, cancellationToken);
            if (pubKeyReply.ErrorCode is uint pubKeyErr)
                throw new HvRdpProtocolException(HvRdpErrorCode.CredSspAuthenticationFailed, $"VMMS CredSSP public-key binding failed with NTSTATUS 0x{pubKeyErr:X8}.");
            if (pubKeyReply.PubKeyAuth is null || pubKeyReply.PubKeyAuth.Length == 0)
                throw new HvRdpProtocolException(HvRdpErrorCode.CredSspAuthenticationFailed, "VMMS CredSSP reply did not include pubKeyAuth.");

            int effectiveVersion = Math.Min(ClientProtocolVersion, pubKeyReply.Version);
            if (!VerifyServerPubKeyBindingPlaintext(effectiveVersion, clientNonce, serverPublicKey, DecryptBlob(pubKeyReply.PubKeyAuth)))
                throw new HvRdpProtocolException(HvRdpErrorCode.CredSspAuthenticationFailed, "VMMS CredSSP server public-key binding verification failed.");

            byte[] finalReqBytes = EncodeTsRequest(ClientProtocolVersion, null, EncryptBlob(EncodeEmptyTsPasswordCredentials()), null, null);
            packetTap?.OnPacket(HvRdpPacketDirection.Outbound, HvRdpPacketLayer.Transport, "CREDSSP_AUTHINFO", finalReqBytes);
            stream.Write(finalReqBytes);
            stream.Flush();

            if (recvBuffered != 0)
                throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Unexpected trailing bytes buffered during CredSSP handshake.");
            return;
        }
    }

    private static (TsRequestMessage Message, int Buffered) ReadTsRequestSync(
        Stream stream,
        byte[] scratch,
        int buffered,
        IHvRdpPacketTap? packetTap,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Asn1DerReader.TryMeasureOuterFrame(scratch.AsSpan(0, buffered), CredSspMaxPduBytes, out int frameLen, out bool malformed))
            {
                ReadOnlySpan<byte> pdu = scratch.AsSpan(0, frameLen);
                packetTap?.OnPacket(HvRdpPacketDirection.Inbound, HvRdpPacketLayer.Transport, "CREDSSP_TSREQUEST", pdu);

                if (!TryDecodeTsRequest(pdu, out TsRequestMessage decoded))
                    throw new HvRdpProtocolException(HvRdpErrorCode.CredSspAuthenticationFailed, "Failed to decode inbound CredSSP TSRequest ASN.1 DER structure.");

                int remaining = buffered - frameLen;
                if (remaining > 0)
                    scratch.AsSpan(frameLen, remaining).CopyTo(scratch);
                return (decoded, remaining);
            }

            if (malformed || buffered >= scratch.Length)
                throw new HvRdpProtocolException(HvRdpErrorCode.CredSspAuthenticationFailed, "Malformed or oversized inbound CredSSP TSRequest ASN.1 frame.");

            int read = stream.Read(scratch.AsSpan(buffered));
            if (read <= 0)
                throw new HvRdpProtocolException(HvRdpErrorCode.CredSspAuthenticationFailed, "VMMS closed TLS connection during CredSSP authentication.");
            buffered += read;
        }
    }
}

using System.Security.Cryptography;
using HvRDP.Transport;

namespace HvRDP.Security;

/// <summary>
/// CredSSP v2–v6 client over Windows <c>secur32.dll</c> SSPI (<c>Negotiate</c>)
/// authenticating exclusively to local Hyper-V VMMS (<c>Microsoft Virtual Console Service/127.0.0.1</c>)
/// with current user outbound handle and strictly empty <c>TSPasswordCreds</c> (zero virtual machine credential delegation).
/// </summary>
internal sealed unsafe partial class CredSspClient : IDisposable
{
    private const int CredSspMaxPduBytes = 64 * 1024;
    private const int ClientProtocolVersion = 6;

    private const uint SecpkgCredOutbound = 0x00000002;
    private const uint SecurityNativeDrep = 0x00000010;
    private const uint SecpkgAttrSizes = 0;

    // ISC_REQ_MUTUAL_AUTH | ISC_REQ_CONFIDENTIALITY | ISC_REQ_USE_SESSION_KEY | ISC_REQ_ALLOCATE_MEMORY
    private const uint IscReqFlags = 0x00000002u | 0x00000010u | 0x00000020u | 0x00000100u;

    private const uint SecBufferVersion = 0;
    private const uint SecBufferData = 1;
    private const uint SecBufferToken = 2;
    private const uint SecBufferPadding = 9;

    private const int SecEOk = 0x00000000;
    private const int SecIContinueNeeded = 0x00090312;

    private static ReadOnlySpan<byte> ClientToServerBindingPrefix => "CredSSP Client-To-Server Binding Hash\0"u8;
    private static ReadOnlySpan<byte> ServerToClientBindingPrefix => "CredSSP Server-To-Client Binding Hash\0"u8;

    private SecHandle _credentials;
    private SecHandle _context;
    private bool _hasCredentials;
    private bool _hasContext;
    private SecPkgContext_Sizes _sizes;
    private uint _actualSignatureBytes;
    private uint _sendSeqNum;
    private uint _recvSeqNum;
    private bool _disposed;

    internal void AcquireCredentials()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_hasCredentials) throw new InvalidOperationException("Credentials already acquired.");
        int status = AcquireCredentialsHandleW(
            null,
            "Negotiate",
            SecpkgCredOutbound,
            null,
            null,
            null,
            null,
            out _credentials,
            out _);

        if (status != SecEOk)
        {
            throw new HvRdpProtocolException(
                HvRdpErrorCode.CredSspAuthenticationFailed,
                $"AcquireCredentialsHandleW('Negotiate') failed with SSPI status 0x{(uint)status:X8}.");
        }
        _hasCredentials = true;
    }

    public async Task AuthenticateAsync(VmConnectTransport transport, IHvRdpPacketTap? packetTap, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        AcquireCredentials();

        byte[] clientNonce = RandomNumberGenerator.GetBytes(32);
        byte[] recvScratch = new byte[CredSspMaxPduBytes];
        int recvBuffered = 0;

        const string targetSpn = "Microsoft Virtual Console Service/127.0.0.1";
        byte[]? incomingNegoToken = null;
        int peerVersion = ClientProtocolVersion;

        while (true)
        {
            int iscStatus = StepInitializeSecurityContext(targetSpn, incomingNegoToken, out byte[]? outgoingNegoToken);

            if (iscStatus == SecIContinueNeeded)
            {
                if (outgoingNegoToken is null || outgoingNegoToken.Length == 0)
                {
                    throw new HvRdpProtocolException(
                        HvRdpErrorCode.CredSspAuthenticationFailed,
                        "SSPI returned SEC_I_CONTINUE_NEEDED with an empty Negotiate token.");
                }

                byte[] reqBytes = EncodeTsRequest(
                    version: ClientProtocolVersion,
                    negoToken: outgoingNegoToken,
                    authInfo: null,
                    pubKeyAuth: null,
                    clientNonce: clientNonce);

                packetTap?.OnPacket(HvRdpPacketDirection.Outbound, HvRdpPacketLayer.Transport, "CREDSSP_TSREQUEST", reqBytes);
                await transport.WriteAsync(reqBytes, cancellationToken).ConfigureAwait(false);

                (TsRequestMessage serverMsg, recvBuffered) = await ReadTsRequestAsync(transport, recvScratch, recvBuffered, packetTap, cancellationToken).ConfigureAwait(false);
                if (serverMsg.ErrorCode is uint ntStatus)
                {
                    throw new HvRdpProtocolException(
                        HvRdpErrorCode.CredSspAuthenticationFailed,
                        $"VMMS CredSSP rejected authentication with NTSTATUS 0x{ntStatus:X8}.");
                }

                peerVersion = serverMsg.Version;
                if (serverMsg.NegoToken is null || serverMsg.NegoToken.Length == 0)
                {
                    throw new HvRdpProtocolException(
                        HvRdpErrorCode.CredSspAuthenticationFailed,
                        "VMMS CredSSP response omitted negoTokens while authentication is in progress.");
                }
                incomingNegoToken = serverMsg.NegoToken;
                continue;
            }

            if (iscStatus != SecEOk)
            {
                throw new HvRdpProtocolException(
                    HvRdpErrorCode.CredSspAuthenticationFailed,
                    $"InitializeSecurityContextW('{targetSpn}') failed with SSPI status 0x{(uint)iscStatus:X8}.");
            }

            QuerySizes();

            // If we never received a server TSRequest yet (e.g. 1-leg Kerberos), send token first or attach pubKeyAuth:
            // §3.1.5: if server hasn't spoken yet, peerVersion is not yet known until server responds unless 1-leg;
            // in Negotiate over VMMS loopback (NTLM or Kerberos mutual auth), ISC_REQ_MUTUAL_AUTH guarantees >= 1 server reply.
            byte[] pubKeyPlain = BuildClientPubKeyBindingPlaintext(peerVersion, clientNonce, transport.ServerPublicKey);
            byte[] encryptedPubKeyAuth = EncryptBlob(pubKeyPlain);

            byte[] pubKeyReqBytes = EncodeTsRequest(
                version: ClientProtocolVersion,
                negoToken: (outgoingNegoToken is { Length: > 0 }) ? outgoingNegoToken : null,
                authInfo: null,
                pubKeyAuth: encryptedPubKeyAuth,
                clientNonce: peerVersion >= 5 ? clientNonce : null);

            packetTap?.OnPacket(HvRdpPacketDirection.Outbound, HvRdpPacketLayer.Transport, "CREDSSP_PUBKEYAUTH", pubKeyReqBytes);
            await transport.WriteAsync(pubKeyReqBytes, cancellationToken).ConfigureAwait(false);

            (TsRequestMessage pubKeyReply, recvBuffered) = await ReadTsRequestAsync(transport, recvScratch, recvBuffered, packetTap, cancellationToken).ConfigureAwait(false);
            if (pubKeyReply.ErrorCode is uint pubKeyErr)
            {
                throw new HvRdpProtocolException(
                    HvRdpErrorCode.CredSspAuthenticationFailed,
                    $"VMMS CredSSP public-key binding failed with NTSTATUS 0x{pubKeyErr:X8}.");
            }
            if (pubKeyReply.PubKeyAuth is null || pubKeyReply.PubKeyAuth.Length == 0)
            {
                throw new HvRdpProtocolException(
                    HvRdpErrorCode.CredSspAuthenticationFailed,
                    "VMMS CredSSP reply did not include pubKeyAuth.");
            }

            int effectiveVersion = Math.Min(ClientProtocolVersion, pubKeyReply.Version);
            byte[] decryptedServerBinding = DecryptBlob(pubKeyReply.PubKeyAuth);
            if (!VerifyServerPubKeyBindingPlaintext(effectiveVersion, clientNonce, transport.ServerPublicKey, decryptedServerBinding))
            {
                throw new HvRdpProtocolException(
                    HvRdpErrorCode.CredSspAuthenticationFailed,
                    "VMMS CredSSP server public-key binding verification failed.");
            }

            // Final leg: send strictly empty TSCredentials (0 plaintext user credential delegation).
            byte[] emptyCredentialsDer = EncodeEmptyTsPasswordCredentials();
            byte[] encryptedAuthInfo = EncryptBlob(emptyCredentialsDer);
            byte[] finalReqBytes = EncodeTsRequest(
                version: ClientProtocolVersion,
                negoToken: null,
                authInfo: encryptedAuthInfo,
                pubKeyAuth: null,
                clientNonce: null);

            packetTap?.OnPacket(HvRdpPacketDirection.Outbound, HvRdpPacketLayer.Transport, "CREDSSP_AUTHINFO", finalReqBytes);
            await transport.WriteAsync(finalReqBytes, cancellationToken).ConfigureAwait(false);

            if (recvBuffered != 0)
            {
                throw new HvRdpProtocolException(
                    HvRdpErrorCode.ProtocolViolation,
                    "Unexpected trailing bytes buffered during CredSSP handshake.");
            }

            return;
        }
    }

    private int StepInitializeSecurityContext(string targetSpn, byte[]? inputToken, out byte[]? outputToken)
    {
        outputToken = null;
        SecBuffer outSecBuf = new()
        {
            cbBuffer = 0,
            BufferType = SecBufferToken,
            pvBuffer = 0,
        };
        SecBufferDesc outDesc = new()
        {
            ulVersion = SecBufferVersion,
            cBuffers = 1,
            pBuffers = &outSecBuf,
        };

        SecHandle existingCtx = _context;
        SecHandle* pExistingCtx = _hasContext ? &existingCtx : null;

        int status;
        if (inputToken is { Length: > 0 })
        {
            fixed (byte* pIn = inputToken)
            {
                SecBuffer inSecBuf = new()
                {
                    cbBuffer = (uint)inputToken.Length,
                    BufferType = SecBufferToken,
                    pvBuffer = (nint)pIn,
                };
                SecBufferDesc inDesc = new()
                {
                    ulVersion = SecBufferVersion,
                    cBuffers = 1,
                    pBuffers = &inSecBuf,
                };

                status = InitializeSecurityContextW(
                    ref _credentials,
                    pExistingCtx,
                    targetSpn,
                    IscReqFlags,
                    0,
                    SecurityNativeDrep,
                    &inDesc,
                    0,
                    out SecHandle newCtx,
                    &outDesc,
                    out _,
                    out _);

                if (!newCtx.IsZero)
                {
                    _context = newCtx;
                    _hasContext = true;
                }
            }
        }
        else
        {
            status = InitializeSecurityContextW(
                ref _credentials,
                pExistingCtx,
                targetSpn,
                IscReqFlags,
                0,
                SecurityNativeDrep,
                null,
                0,
                out SecHandle newCtx,
                &outDesc,
                out _,
                out _);

            if (!newCtx.IsZero)
            {
                _context = newCtx;
                _hasContext = true;
            }
        }

        try
        {
            if (outSecBuf.pvBuffer != 0 && outSecBuf.cbBuffer > 0)
            {
                outputToken = new ReadOnlySpan<byte>((void*)outSecBuf.pvBuffer, (int)outSecBuf.cbBuffer).ToArray();
            }
        }
        finally
        {
            if (outSecBuf.pvBuffer != 0)
                _ = FreeContextBuffer(outSecBuf.pvBuffer);
        }

        return status;
    }

    private void QuerySizes()
    {
        SecPkgContext_Sizes sizes = default;
        int status = QueryContextAttributesW(ref _context, SecpkgAttrSizes, &sizes);
        if (status != SecEOk || sizes.cbSecurityTrailer == 0)
        {
            throw new HvRdpProtocolException(
                HvRdpErrorCode.CredSspAuthenticationFailed,
                $"QueryContextAttributesW(SECPKG_ATTR_SIZES) failed with status 0x{(uint)status:X8}.");
        }
        _sizes = sizes;
        _actualSignatureBytes = sizes.cbSecurityTrailer;
    }

    private byte[] EncryptBlob(ReadOnlySpan<byte> plaintext)
    {
        uint trailerCap = _sizes.cbSecurityTrailer;
        uint padCap = _sizes.cbBlockSize > 1 ? _sizes.cbBlockSize : 0u;
        byte[] work = new byte[checked((int)(trailerCap + (uint)plaintext.Length + padCap))];
        plaintext.CopyTo(work.AsSpan((int)trailerCap));

        fixed (byte* pWork = work)
        {
            SecBuffer* bufs = stackalloc SecBuffer[3];
            bufs[0] = new SecBuffer
            {
                BufferType = SecBufferToken,
                cbBuffer = trailerCap,
                pvBuffer = (nint)pWork,
            };
            bufs[1] = new SecBuffer
            {
                BufferType = SecBufferData,
                cbBuffer = (uint)plaintext.Length,
                pvBuffer = (nint)(pWork + trailerCap),
            };
            uint count = 2;
            if (padCap > 0)
            {
                bufs[2] = new SecBuffer
                {
                    BufferType = SecBufferPadding,
                    cbBuffer = padCap,
                    pvBuffer = (nint)(pWork + trailerCap + plaintext.Length),
                };
                count = 3;
            }

            SecBufferDesc desc = new()
            {
                ulVersion = SecBufferVersion,
                cBuffers = count,
                pBuffers = bufs,
            };

            int status = EncryptMessage(ref _context, 0, &desc, _sendSeqNum++);
            if (status != SecEOk)
            {
                throw new HvRdpProtocolException(
                    HvRdpErrorCode.CredSspAuthenticationFailed,
                    $"SSPI EncryptMessage failed with status 0x{(uint)status:X8}.");
            }

            uint sigLen = bufs[0].cbBuffer;
            uint dataLen = bufs[1].cbBuffer;
            uint padLen = count == 3 ? bufs[2].cbBuffer : 0u;
            if (sigLen > 0)
                _actualSignatureBytes = sigLen;

            byte[] output = new byte[checked((int)(sigLen + dataLen + padLen))];
            new ReadOnlySpan<byte>((void*)bufs[0].pvBuffer, (int)sigLen).CopyTo(output);
            new ReadOnlySpan<byte>((void*)bufs[1].pvBuffer, (int)dataLen).CopyTo(output.AsSpan((int)sigLen));
            if (padLen > 0)
            {
                new ReadOnlySpan<byte>((void*)bufs[2].pvBuffer, (int)padLen)
                    .CopyTo(output.AsSpan((int)(sigLen + dataLen)));
            }
            return output;
        }
    }

    private byte[] DecryptBlob(ReadOnlySpan<byte> ciphertext)
    {
        uint sigLen = _actualSignatureBytes;
        if (ciphertext.Length < sigLen)
        {
            throw new HvRdpProtocolException(
                HvRdpErrorCode.CredSspAuthenticationFailed,
                "Inbound CredSSP encrypted blob is smaller than SSPI security trailer.");
        }

        byte[] copy = ciphertext.ToArray();
        fixed (byte* pCopy = copy)
        {
            SecBuffer* bufs = stackalloc SecBuffer[2];
            bufs[0] = new SecBuffer
            {
                BufferType = SecBufferToken,
                cbBuffer = sigLen,
                pvBuffer = (nint)pCopy,
            };
            bufs[1] = new SecBuffer
            {
                BufferType = SecBufferData,
                cbBuffer = (uint)(copy.Length - (int)sigLen),
                pvBuffer = (nint)(pCopy + sigLen),
            };

            SecBufferDesc desc = new()
            {
                ulVersion = SecBufferVersion,
                cBuffers = 2,
                pBuffers = bufs,
            };

            int status = DecryptMessage(ref _context, &desc, _recvSeqNum++, out _);
            if (status != SecEOk)
            {
                throw new HvRdpProtocolException(
                    HvRdpErrorCode.CredSspAuthenticationFailed,
                    $"SSPI DecryptMessage failed with status 0x{(uint)status:X8}.");
            }

            return new ReadOnlySpan<byte>((void*)bufs[1].pvBuffer, (int)bufs[1].cbBuffer).ToArray();
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        if (_hasContext)
        {
            _ = DeleteSecurityContext(ref _context);
            _context = default;
            _hasContext = false;
        }

        if (_hasCredentials)
        {
            _ = FreeCredentialsHandle(ref _credentials);
            _credentials = default;
            _hasCredentials = false;
        }
    }
}

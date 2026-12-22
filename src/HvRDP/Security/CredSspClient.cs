using System.Runtime.InteropServices;
using System.Security.Cryptography;
using HvRDP.Transport;

namespace HvRDP.Security;

/// <summary>
/// Pure C# CredSSP v2–v6 (<c>MS-CSSP</c>) client over Windows <c>secur32.dll</c> SSPI (<c>Negotiate</c>)
/// authenticating exclusively to local Hyper-V VMMS (<c>Microsoft Virtual Console Service/127.0.0.1</c>)
/// with current user outbound handle and strictly empty <c>TSPasswordCreds</c> (zero guest credential delegation).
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

    [StructLayout(LayoutKind.Sequential)]
    private struct SecHandle
    {
        public nint dwLower;
        public nint dwUpper;
        public readonly bool IsZero => dwLower == 0 && dwUpper == 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SecBuffer
    {
        public uint cbBuffer;
        public uint BufferType;
        public nint pvBuffer;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SecBufferDesc
    {
        public uint ulVersion;
        public uint cBuffers;
        public SecBuffer* pBuffers;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SecPkgContext_Sizes
    {
        public uint cbMaxToken;
        public uint cbMaxSignature;
        public uint cbBlockSize;
        public uint cbSecurityTrailer;
    }

    internal readonly record struct TsRequestMessage(
        int Version,
        byte[]? NegoToken,
        byte[]? AuthInfo,
        byte[]? PubKeyAuth,
        uint? ErrorCode,
        byte[]? ClientNonce);

    [LibraryImport("secur32.dll", EntryPoint = "AcquireCredentialsHandleW", StringMarshalling = StringMarshalling.Utf16)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int AcquireCredentialsHandleW(
        string? pszPrincipal,
        string pszPackage,
        uint fCredentialUse,
        void* pvLogonId,
        void* pAuthData,
        void* pGetKeyFn,
        void* pvGetKeyArgument,
        out SecHandle phCredential,
        out long ptsExpiry);

    [LibraryImport("secur32.dll", EntryPoint = "InitializeSecurityContextW", StringMarshalling = StringMarshalling.Utf16)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int InitializeSecurityContextW(
        ref SecHandle phCredential,
        SecHandle* phContext,
        string pszTargetName,
        uint fContextReq,
        uint reserved1,
        uint targetDataRep,
        SecBufferDesc* pInput,
        uint reserved2,
        out SecHandle phNewContext,
        SecBufferDesc* pOutput,
        out uint pfContextAttr,
        out long ptsExpiry);

    [LibraryImport("secur32.dll", EntryPoint = "QueryContextAttributesW")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int QueryContextAttributesW(
        ref SecHandle phContext,
        uint ulAttribute,
        void* pBuffer);

    [LibraryImport("secur32.dll", EntryPoint = "EncryptMessage")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int EncryptMessage(
        ref SecHandle phContext,
        uint fQOP,
        SecBufferDesc* pMessage,
        uint messageSeqNo);

    [LibraryImport("secur32.dll", EntryPoint = "DecryptMessage")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int DecryptMessage(
        ref SecHandle phContext,
        SecBufferDesc* pMessage,
        uint messageSeqNo,
        out uint pfQOP);

    [LibraryImport("secur32.dll", EntryPoint = "FreeContextBuffer")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int FreeContextBuffer(nint pvContextBuffer);

    [LibraryImport("secur32.dll", EntryPoint = "DeleteSecurityContext")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int DeleteSecurityContext(ref SecHandle phContext);

    [LibraryImport("secur32.dll", EntryPoint = "FreeCredentialsHandle")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int FreeCredentialsHandle(ref SecHandle phCredential);

    private SecHandle _credentials;
    private SecHandle _context;
    private bool _hasCredentials;
    private bool _hasContext;
    private SecPkgContext_Sizes _sizes;
    private uint _actualSignatureBytes;
    private uint _sendSeqNum;
    private uint _recvSeqNum;
    private bool _disposed;

    public async Task AuthenticateAsync(VmConnectTransport transport, IHvRdpPacketTap? packetTap, CancellationToken cancellationToken)
    {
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
            // [MS-CSSP] §3.1.5: if server hasn't spoken yet, peerVersion is not yet known until server responds unless 1-leg;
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

    internal static byte[] BuildClientPubKeyBindingPlaintext(int peerVersion, ReadOnlySpan<byte> clientNonce, ReadOnlySpan<byte> serverPublicKey)
    {
        if (peerVersion >= 5)
        {
            byte[] input = new byte[ClientToServerBindingPrefix.Length + clientNonce.Length + serverPublicKey.Length];
            ClientToServerBindingPrefix.CopyTo(input);
            clientNonce.CopyTo(input.AsSpan(ClientToServerBindingPrefix.Length));
            serverPublicKey.CopyTo(input.AsSpan(ClientToServerBindingPrefix.Length + clientNonce.Length));
            return SHA256.HashData(input);
        }

        return serverPublicKey.ToArray();
    }

    internal static bool VerifyServerPubKeyBindingPlaintext(
        int peerVersion,
        ReadOnlySpan<byte> clientNonce,
        ReadOnlySpan<byte> serverPublicKey,
        ReadOnlySpan<byte> actualDecrypted)
    {
        if (peerVersion >= 5)
        {
            byte[] input = new byte[ServerToClientBindingPrefix.Length + clientNonce.Length + serverPublicKey.Length];
            ServerToClientBindingPrefix.CopyTo(input);
            clientNonce.CopyTo(input.AsSpan(ServerToClientBindingPrefix.Length));
            serverPublicKey.CopyTo(input.AsSpan(ServerToClientBindingPrefix.Length + clientNonce.Length));
            Span<byte> expectedHash = stackalloc byte[32];
            SHA256.HashData(input, expectedHash);
            return CryptographicOperations.FixedTimeEquals(expectedHash, actualDecrypted);
        }

        if (serverPublicKey.IsEmpty || actualDecrypted.Length != serverPublicKey.Length)
            return false;

        byte[] expectedLegacy = serverPublicKey.ToArray();
        unchecked
        {
            expectedLegacy[0]++;
        }
        return CryptographicOperations.FixedTimeEquals(expectedLegacy, actualDecrypted);
    }

    /// <summary>
    /// Encodes <c>TSCredentials</c> (<c>credType = 1 [TSPasswordCreds]</c>) with empty UTF-16 domain/user/password.
    /// </summary>
    internal static byte[] EncodeEmptyTsPasswordCredentials()
    {
        byte[] emptyOctets = Asn1DerWriter.EncodeOctetString([]);
        byte[] passwordCreds = Asn1DerWriter.EncodeSequence(
            Asn1DerWriter.EncodeContextExplicit(0, emptyOctets), // domainName [0] OCTET STRING
            Asn1DerWriter.EncodeContextExplicit(1, emptyOctets), // userName   [1] OCTET STRING
            Asn1DerWriter.EncodeContextExplicit(2, emptyOctets)); // password   [2] OCTET STRING

        return Asn1DerWriter.EncodeSequence(
            Asn1DerWriter.EncodeContextExplicit(0, Asn1DerWriter.EncodeInteger(1)), // credType [0] INTEGER (1 = TSPasswordCreds)
            Asn1DerWriter.EncodeContextExplicit(1, Asn1DerWriter.EncodeOctetString(passwordCreds))); // credentials [1] OCTET STRING
    }

    internal static byte[] EncodeTsRequest(
        int version,
        ReadOnlySpan<byte> negoToken,
        ReadOnlySpan<byte> authInfo,
        ReadOnlySpan<byte> pubKeyAuth,
        ReadOnlySpan<byte> clientNonce)
    {
        var fields = new List<byte[]>(5)
        {
            Asn1DerWriter.EncodeContextExplicit(0, Asn1DerWriter.EncodeInteger(version)),
        };

        if (!negoToken.IsEmpty)
        {
            // NegoData ::= SEQUENCE OF SEQUENCE { negoToken [0] OCTET STRING }
            byte[] item = Asn1DerWriter.EncodeSequence(
                Asn1DerWriter.EncodeContextExplicit(0, Asn1DerWriter.EncodeOctetString(negoToken)));
            byte[] negoDataSeq = Asn1DerWriter.EncodeSequence(item);
            fields.Add(Asn1DerWriter.EncodeContextExplicit(1, negoDataSeq));
        }

        if (!authInfo.IsEmpty)
            fields.Add(Asn1DerWriter.EncodeContextExplicit(2, Asn1DerWriter.EncodeOctetString(authInfo)));

        if (!pubKeyAuth.IsEmpty)
            fields.Add(Asn1DerWriter.EncodeContextExplicit(3, Asn1DerWriter.EncodeOctetString(pubKeyAuth)));

        if (!clientNonce.IsEmpty)
            fields.Add(Asn1DerWriter.EncodeContextExplicit(5, Asn1DerWriter.EncodeOctetString(clientNonce)));

        return Asn1DerWriter.EncodeSequence(fields.ToArray());
    }

    internal static bool TryDecodeTsRequest(ReadOnlySpan<byte> der, out TsRequestMessage message)
    {
        message = default;
        var root = new Asn1DerReader(der);
        if (!root.TryReadSequence(out var seq) || root.HasData)
            return false;

        int? version = null;
        byte[]? negoToken = null;
        byte[]? authInfo = null;
        byte[]? pubKeyAuth = null;
        uint? errorCode = null;
        byte[]? clientNonce = null;

        while (seq.HasData)
        {
            if (!seq.TryReadTagAndValue(out byte tag, out var fieldBody))
                return false;

            if ((tag & 0xE0) != 0xA0)
                return false;

            int fieldNum = tag & 0x1F;
            var inner = new Asn1DerReader(fieldBody);
            switch (fieldNum)
            {
                case 0: // version [0] INTEGER
                    if (!inner.TryReadInt32(out int v) || inner.HasData)
                        return false;
                    version = v;
                    break;

                case 1: // negoTokens [1] NegoData
                    if (!inner.TryReadSequence(out var negoSeq) || inner.HasData)
                        return false;
                    if (negoSeq.HasData)
                    {
                        if (!negoSeq.TryReadSequence(out var itemSeq))
                            return false;
                        if (!itemSeq.TryReadContextExplicit(0, out var tokCtx) ||
                            !tokCtx.TryReadOctetString(out var tokBytes))
                        {
                            return false;
                        }
                        negoToken = tokBytes.ToArray();
                    }
                    break;

                case 2: // authInfo [2] OCTET STRING
                    if (!inner.TryReadOctetString(out var authBytes) || inner.HasData)
                        return false;
                    authInfo = authBytes.ToArray();
                    break;

                case 3: // pubKeyAuth [3] OCTET STRING
                    if (!inner.TryReadOctetString(out var pubBytes) || inner.HasData)
                        return false;
                    pubKeyAuth = pubBytes.ToArray();
                    break;

                case 4: // errorCode [4] INTEGER
                    if (!inner.TryReadInt32(out int errVal) || inner.HasData)
                        return false;
                    errorCode = unchecked((uint)errVal);
                    break;

                case 5: // clientNonce [5] OCTET STRING
                    if (!inner.TryReadOctetString(out var nonceBytes) || inner.HasData)
                        return false;
                    clientNonce = nonceBytes.ToArray();
                    break;

                default:
                    // Ignore unknown future CredSSP extensions safely.
                    break;
            }
        }

        if (version is null)
            return false;

        message = new TsRequestMessage(version.Value, negoToken, authInfo, pubKeyAuth, errorCode, clientNonce);
        return true;
    }

    private static async Task<(TsRequestMessage Message, int Buffered)> ReadTsRequestAsync(
        VmConnectTransport transport,
        byte[] scratch,
        int buffered,
        IHvRdpPacketTap? packetTap,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            if (Asn1DerReader.TryMeasureOuterFrame(scratch.AsSpan(0, buffered), CredSspMaxPduBytes, out int frameLen, out bool malformed))
            {
                ReadOnlySpan<byte> pdu = scratch.AsSpan(0, frameLen);
                packetTap?.OnPacket(HvRdpPacketDirection.Inbound, HvRdpPacketLayer.Transport, "CREDSSP_TSREQUEST", pdu);

                if (!TryDecodeTsRequest(pdu, out TsRequestMessage decoded))
                {
                    throw new HvRdpProtocolException(
                        HvRdpErrorCode.CredSspAuthenticationFailed,
                        "Failed to decode inbound CredSSP TSRequest ASN.1 DER structure.");
                }

                int remaining = buffered - frameLen;
                if (remaining > 0)
                    scratch.AsSpan(frameLen, remaining).CopyTo(scratch);
                return (decoded, remaining);
            }

            if (malformed || buffered >= scratch.Length)
            {
                throw new HvRdpProtocolException(
                    HvRdpErrorCode.CredSspAuthenticationFailed,
                    "Malformed or oversized inbound CredSSP TSRequest ASN.1 frame.");
            }

            int read = await transport.ReadAsync(scratch.AsMemory(buffered), cancellationToken).ConfigureAwait(false);
            if (read <= 0)
            {
                throw new HvRdpProtocolException(
                    HvRdpErrorCode.CredSspAuthenticationFailed,
                    "VMMS closed TLS connection during CredSSP authentication.");
            }
            buffered += read;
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

using System.Buffers.Binary;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using HvRDP.Protocol;

namespace HvRDP.Transport;

/// <summary>
/// Loopback-locked (<c>127.0.0.1:2179</c>) Hyper-V VMConnect transport:
/// verifies VMMS peer ownership, sends <c>RDP_PRECONNECTION_PDU_V2</c> in cleartext,
/// and upgrades to SChannel TLS 1.2/1.3 while capturing the server certificate public key for CredSSP binding.
/// </summary>
internal sealed class VmConnectTransport : IAsyncDisposable
{
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly Stream? _testReadStream;
    private readonly Stream? _testWriteStream;
    private Socket? _socket;
    private NetworkStream? _networkStream;
    private SslStream? _sslStream;
    private SslStream? _innerSslStream;
    private byte[] _serverPublicKey = [];
    private byte[] _serverCertificateDer = [];
    private uint _verifiedVmmsPid;
    private int _localPort;
    private int _disposed;

    public VmConnectTransport()
    {
    }

    internal VmConnectTransport(Stream testReadStream, Stream testWriteStream)
    {
        ArgumentNullException.ThrowIfNull(testReadStream);
        ArgumentNullException.ThrowIfNull(testWriteStream);
        _testReadStream = testReadStream;
        _testWriteStream = testWriteStream;
    }

    public ReadOnlySpan<byte> ServerPublicKey => _serverPublicKey;
    public ReadOnlySpan<byte> ServerCertificateDer => _serverCertificateDer;
    public uint VerifiedVmmsPid => _verifiedVmmsPid;
    public int LocalPort => _localPort;

    /// <summary>
    /// Encodes <c>RDP_PRECONNECTION_PDU_V2</c> (<c>MS-RDPBCGR §2.2.1.3.2</c>).
    /// </summary>
    public static byte[] BuildPreconnectionPduV2(Guid vmId, bool enhancedMode)
    {
        if (vmId == Guid.Empty)
            throw new ArgumentException("VmId cannot be Guid.Empty.", nameof(vmId));

        string vmGuidText = vmId.ToString("D");
        string pcbText = enhancedMode ? string.Concat(vmGuidText, ";EnhancedMode=1") : vmGuidText;

        // cchPCB includes the trailing UTF-16LE null terminator.
        ushort cchPcb = checked((ushort)(pcbText.Length + 1));
        uint cbSize = checked((uint)(18 + cchPcb * 2));

        byte[] pdu = new byte[cbSize];
        Span<byte> span = pdu;
        BinaryPrimitives.WriteUInt32LittleEndian(span[0..4], cbSize);
        BinaryPrimitives.WriteUInt32LittleEndian(span[4..8], 0u); // flags
        BinaryPrimitives.WriteUInt32LittleEndian(span[8..12], 2u); // version = RDP_PRECONNECTION_PDU_V2
        BinaryPrimitives.WriteUInt32LittleEndian(span[12..16], 0u); // id
        BinaryPrimitives.WriteUInt16LittleEndian(span[16..18], cchPcb);

        int written = Encoding.Unicode.GetBytes(pcbText.AsSpan(), span[18..]);
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(18 + written, 2), 0);
        return pdu;
    }

    public async Task ConnectAndUpgradeTlsAsync(Guid vmId, bool enhancedMode, IHvRdpPacketTap? packetTap, CancellationToken cancellationToken)
    {
        _verifiedVmmsPid = VmmsPeerVerifier.VerifyVmmsServiceAndListener();

        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);

        try
        {
            socket.NoDelay = true;
            await socket.ConnectAsync(IPAddress.Loopback, HvRdpLimits.VmConnectPort, cancellationToken).ConfigureAwait(false);
            if (socket.LocalEndPoint is not IPEndPoint localEp || !IPAddress.Loopback.Equals(localEp.Address))
            {
                throw new HvRdpProtocolException(
                    HvRdpErrorCode.VmmsVerificationFailed,
                    "Connected socket local endpoint is not IPv4 loopback 127.0.0.1.");
            }

            _localPort = localEp.Port;
            VmmsPeerVerifier.VerifyEstablishedLoopbackPeer(_localPort, _verifiedVmmsPid);

            byte[] pcbPdu = BuildPreconnectionPduV2(vmId, enhancedMode);
            packetTap?.OnPacket(HvRdpPacketDirection.Outbound, HvRdpPacketLayer.Transport, "PCB_V2", pcbPdu);

            var netStream = _networkStream = new NetworkStream(socket, ownsSocket: false);
            await netStream.WriteAsync(pcbPdu, cancellationToken).ConfigureAwait(false);
            await netStream.FlushAsync(cancellationToken).ConfigureAwait(false);

            var sslStream = _sslStream = new SslStream(netStream, leaveInnerStreamOpen: false);
            var sslOptions = CreateVmmsTlsOptions();

            try
            {
                await sslStream.AuthenticateAsClientAsync(sslOptions, cancellationToken).ConfigureAwait(false);
            }
            catch (HvRdpProtocolException)
            {
                throw;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new HvRdpProtocolException(
                    HvRdpErrorCode.TlsHandshakeFailed,
                    $"VMMS outer TLS handshake failed: {ex.Message}",
                    ex);
            }

            if (_serverPublicKey.Length == 0)
            {
                throw new HvRdpProtocolException(
                    HvRdpErrorCode.TlsHandshakeFailed,
                    "VMMS outer TLS handshake completed without capturing server SubjectPublicKey.");
            }

            _socket = socket;
        }
        catch
        {
            try { socket.Dispose(); } catch { }
            throw;
        }
    }

    // Each VMMS connection must negotiate a fresh outer TLS session. Reusing
    // a session can fail on the first CredSSP response after reconnecting
    // (SEC_E_INTERNAL_ERROR), even when the new TLS handshake succeeds.
    internal SslClientAuthenticationOptions CreateVmmsTlsOptions() => new()
    {
        TargetHost = HvRdpLimits.LoopbackHost,
        AllowTlsResume = false,
        EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
        CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
        RemoteCertificateValidationCallback = ValidateVmmsServerCertificate,
    };

    private bool ValidateVmmsServerCertificate(
        object sender,
        X509Certificate? certificate,
        X509Chain? chain,
        SslPolicyErrors sslPolicyErrors)
    {
        _ = sender;
        _ = chain;
        _ = sslPolicyErrors;

        if (certificate is null)
            return false;

        // Re-verify that the local loopback socket is still owned by %SystemRoot%\System32\vmms.exe.
        VmmsPeerVerifier.VerifyEstablishedLoopbackPeer(_localPort, _verifiedVmmsPid);

        // [MS-CSSP] §3.1.5: SubjectPublicKey is the raw BIT STRING payload of SubjectPublicKeyInfo.
        byte[] pubKey = certificate.GetPublicKey();
        if (pubKey.Length == 0)
            return false;

        _serverPublicKey = pubKey;
        _serverCertificateDer = certificate.Export(X509ContentType.Cert);
        return true;
    }

    /// <summary>
    /// Upgrades the inner guest stream inside the VMMS outer TLS tunnel to nested TLS 1.2/1.3
    /// when a guest RDP server (e.g. Linux <c>xrdp</c> over <c>hv_sock</c> with <c>security_layer=tls</c>)
    /// selects <c>PROTOCOL_SSL</c> on the inner X.224 Connection Confirm.
    /// </summary>
    public async Task UpgradeInnerTlsAsync(CancellationToken cancellationToken)
    {
        SslStream outer = _sslStream ?? throw new ObjectDisposedException(nameof(VmConnectTransport));
        VmmsPeerVerifier.VerifyEstablishedLoopbackPeer(_localPort, _verifiedVmmsPid);

        var innerSsl = new SslStream(outer, leaveInnerStreamOpen: true);
        var innerOptions = new SslClientAuthenticationOptions
        {
            TargetHost = HvRdpLimits.LoopbackHost,
            EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
            CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
            RemoteCertificateValidationCallback = static (_, cert, _, _) => cert is not null,
        };

        try
        {
            await innerSsl.AuthenticateAsClientAsync(innerOptions, cancellationToken).ConfigureAwait(false);
            _innerSslStream = innerSsl;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            try { await innerSsl.DisposeAsync().ConfigureAwait(false); } catch { }
            throw;
        }
        catch (Exception ex)
        {
            try { await innerSsl.DisposeAsync().ConfigureAwait(false); } catch { }
            throw new HvRdpProtocolException(
                HvRdpErrorCode.TlsHandshakeFailed,
                $"Guest inner TLS handshake failed: {ex.Message}",
                ex);
        }
    }

    public ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken)
    {
        Stream active = _testReadStream ?? (Stream?)_innerSslStream ?? _sslStream ?? throw new ObjectDisposedException(nameof(VmConnectTransport));
        return active.ReadAsync(buffer, cancellationToken);
    }

    public async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken)
    {
        Stream active = _testWriteStream ?? (Stream?)_innerSslStream ?? _sslStream ?? throw new ObjectDisposedException(nameof(VmConnectTransport));
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await active.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
            await active.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>
    /// Atomically wraps <paramref name="clearPayload"/> with the optional security header / Standard RDP Security RC4 cipher
    /// and transmits the MCS <c>SendDataRequest</c> TPKT under <see cref="_writeLock"/> so RC4 cipher state and wire order never diverge.
    /// </summary>
    internal async ValueTask WriteMcsSendDataAsync(
        ushort userChannelId,
        ushort targetChannelId,
        ushort secFlags,
        ReadOnlyMemory<byte> clearPayload,
        IRdpSecurityLayer? securityLayer,
        CancellationToken cancellationToken)
    {
        Stream active = _testWriteStream ?? (Stream?)_innerSslStream ?? _sslStream ?? throw new ObjectDisposedException(nameof(VmConnectTransport));
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            byte[] tpkt;
            if (securityLayer is { IsEncrypted: true })
            {
                byte[] wrapped = securityLayer.WrapSlowPathPayload(secFlags, clearPayload.Span);
                tpkt = McsSession.BuildSendDataRequestTpkt(userChannelId, targetChannelId, wrapped);
            }
            else if (secFlags != 0)
            {
                byte[] withBasicSec = new byte[4 + clearPayload.Length];
                BinaryPrimitives.WriteUInt16LittleEndian(withBasicSec.AsSpan(0, 2), secFlags);
                BinaryPrimitives.WriteUInt16LittleEndian(withBasicSec.AsSpan(2, 2), 0);
                clearPayload.Span.CopyTo(withBasicSec.AsSpan(4));
                tpkt = McsSession.BuildSendDataRequestTpkt(userChannelId, targetChannelId, withBasicSec);
            }
            else
            {
                tpkt = McsSession.BuildSendDataRequestTpkt(userChannelId, targetChannelId, clearPayload.Span);
            }

            await active.WriteAsync(tpkt, cancellationToken).ConfigureAwait(false);
            await active.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>
    /// Atomically encodes and encrypts (if Standard RDP Security is active) a FastPath input command under <see cref="_writeLock"/>.
    /// </summary>
    internal async ValueTask WriteFastPathInputAsync(
        Memory.OutboundCommand cmd,
        IRdpSecurityLayer? securityLayer,
        IHvRdpPacketTap? packetTap,
        CancellationToken cancellationToken)
    {
        Stream active = _testWriteStream ?? (Stream?)_innerSslStream ?? _sslStream ?? throw new ObjectDisposedException(nameof(VmConnectTransport));
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            byte[] fpPdu = FastPathCodec.EncodeInputCommand(in cmd, securityLayer);
            if (fpPdu.Length > 0)
            {
                packetTap?.OnPacket(HvRdpPacketDirection.Outbound, HvRdpPacketLayer.FastPath, "FASTPATH_INPUT", fpPdu);
                await active.WriteAsync(fpPdu, cancellationToken).ConfigureAwait(false);
                await active.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public void Abort()
    {
        try { _socket?.Shutdown(SocketShutdown.Both); } catch { }
        try { _socket?.Close(); } catch { }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        Abort();
        if (_innerSslStream is not null)
        {
            try { await _innerSslStream.DisposeAsync().ConfigureAwait(false); } catch { }
        }
        if (_sslStream is not null)
        {
            try { await _sslStream.DisposeAsync().ConfigureAwait(false); } catch { }
        }
        if (_networkStream is not null)
        {
            try { await _networkStream.DisposeAsync().ConfigureAwait(false); } catch { }
        }
        try { _socket?.Dispose(); } catch { }
        _writeLock.Dispose();
    }
}

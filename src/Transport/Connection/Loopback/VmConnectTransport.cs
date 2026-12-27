using System.Buffers.Binary;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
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
internal sealed partial class VmConnectTransport : IAsyncDisposable
{
    private static readonly IPEndPoint LoopbackVmConnectEndPoint = new(IPAddress.Loopback, HvRdpLimits.VmConnectPort);
    internal ConnectionWriter Writer { get; }
    private readonly Stream? _testReadStream;
    private readonly Stream? _testWriteStream;
    private readonly PinnedWriteStream _pinnedWriteStream;
    private readonly object _workerGate = new();
    private TransportIoWorker? _readWorker;
    private TransportIoWorker? _writeWorker;
    private Socket? _socket;
    private NetworkStream? _networkStream;
    private SslStream? _sslStream;
    private SslStream? _innerSslStream;
    private byte[] _serverPublicKey = [];
    private byte[] _serverCertificateDer = [];
    private uint _verifiedVmmsPid;
    private int _localPort;
    private int _usedLiveWorkers;
    private int _disposed;

    public VmConnectTransport()
    {
        _pinnedWriteStream = new PinnedWriteStream(this);
        Writer = new(() => _testWriteStream
            ?? (_writeWorker is not null && (_innerSslStream is not null || _sslStream is not null) ? _pinnedWriteStream : null)
            ?? (Stream?)_innerSslStream
            ?? _sslStream
            ?? throw new ObjectDisposedException(nameof(VmConnectTransport)));
    }

    internal VmConnectTransport(Stream testReadStream, Stream testWriteStream) : this()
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
    internal SslProtocols OuterTlsProtocol => _sslStream?.SslProtocol ?? SslProtocols.None;
    internal bool HasLiveIoWorkers => Volatile.Read(ref _usedLiveWorkers) != 0;
    internal TransportIoWorker? WriteWorker => Volatile.Read(ref _writeWorker);

    /// <summary>
    /// Encodes <c>RDP_PRECONNECTION_PDU_V2</c> .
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

    private (TransportIoWorker Read, TransportIoWorker Write) EnsureLiveWorkers()
    {
        lock (_workerGate)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            Volatile.Write(ref _usedLiveWorkers, 1);
            _writeWorker ??= new TransportIoWorker("HvRDP transport write");
            _readWorker ??= new TransportIoWorker("HvRDP transport read");
            return (_readWorker, _writeWorker);
        }
    }

    public async Task ConnectAndUpgradeTlsAsync(Guid vmId, bool enhancedMode, IHvRdpPacketTap? packetTap, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (_socket is not null) throw new InvalidOperationException("Transport already opened.");
        cancellationToken.ThrowIfCancellationRequested();

        var (_, writeWorker) = EnsureLiveWorkers();
        byte[] pcbPdu = BuildPreconnectionPduV2(vmId, enhancedMode);
        using var reg = cancellationToken.UnsafeRegister(static s => ((VmConnectTransport)s!).Abort(), this);

        try
        {
            await writeWorker.RunAsync(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
                _verifiedVmmsPid = VmmsPeerVerifier.VerifyVmmsServiceAndListener();

                var socket = _socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                socket.NoDelay = true;
                socket.Connect(LoopbackVmConnectEndPoint);
                if (socket.LocalEndPoint is not IPEndPoint localEp || !IPAddress.Loopback.Equals(localEp.Address))
                {
                    throw new HvRdpProtocolException(
                        HvRdpErrorCode.VmmsVerificationFailed,
                        "Connected socket local endpoint is not IPv4 loopback 127.0.0.1.");
                }

                _localPort = localEp.Port;
                VmmsPeerVerifier.VerifyEstablishedLoopbackPeer(_localPort, _verifiedVmmsPid);

                packetTap?.OnPacket(HvRdpPacketDirection.Outbound, HvRdpPacketLayer.Transport, "PCB_V2", pcbPdu);

                var netStream = _networkStream = new NetworkStream(socket, ownsSocket: false);
                netStream.Write(pcbPdu);
                netStream.Flush();

                var sslStream = _sslStream = new SslStream(netStream, leaveInnerStreamOpen: false);
                var sslOptions = CreateVmmsTlsOptions();
                try
                {
                    sslStream.AuthenticateAsClient(sslOptions);
                }
                catch (HvRdpProtocolException)
                {
                    throw;
                }
                catch (Exception) when (cancellationToken.IsCancellationRequested)
                {
                    throw new OperationCanceledException(cancellationToken);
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
                return 0;
            }).ConfigureAwait(false);
        }
        catch (Exception ex) when (cancellationToken.IsCancellationRequested && ex is not HvRdpProtocolException)
        {
            await DisposeAsync().ConfigureAwait(false);
            throw new OperationCanceledException(cancellationToken);
        }
        catch
        {
            await DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    internal async Task<T> RunOnWriteWorkerAsync<T>(Func<Stream, T> action, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        cancellationToken.ThrowIfCancellationRequested();

        TransportIoWorker worker = _writeWorker ?? throw new ObjectDisposedException(nameof(VmConnectTransport));
        Stream active = (Stream?)_innerSslStream ?? _sslStream ?? throw new ObjectDisposedException(nameof(VmConnectTransport));
        using var reg = cancellationToken.UnsafeRegister(static s => ((VmConnectTransport)s!).Abort(), this);
        try
        {
            return await worker.RunAsync(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
                return action(active);
            }).ConfigureAwait(false);
        }
        catch (Exception ex) when (cancellationToken.IsCancellationRequested && ex is not HvRdpProtocolException)
        {
            throw new OperationCanceledException(cancellationToken);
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

        // §3.1.5: SubjectPublicKey is the raw BIT STRING payload of SubjectPublicKeyInfo.
        byte[] pubKey = certificate.GetPublicKey();
        if (pubKey.Length == 0)
            return false;

        _serverPublicKey = pubKey;
        _serverCertificateDer = certificate.Export(X509ContentType.Cert);
        ReleaseChainElements(chain, certificate);
        return true;
    }

    private static void ReleaseChainElements(X509Chain? chain, X509Certificate? activeCert)
    {
        if (chain is null)
            return;
        foreach (X509ChainElement element in chain.ChainElements)
        {
            if (!ReferenceEquals(element.Certificate, activeCert))
                element.Certificate.Dispose();
        }
        chain.Reset();
    }

    /// <summary>
    /// Upgrades the inner virtual machine stream inside the VMMS outer TLS tunnel to nested TLS 1.2/1.3
    /// when a virtual machine RDP server (e.g. Linux <c>xrdp</c> over <c>hv_sock</c> with <c>security_layer=tls</c>)
    /// selects <c>PROTOCOL_SSL</c> on the inner X.224 Connection Confirm.
    /// </summary>
    public async Task UpgradeInnerTlsAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (_innerSslStream is not null) throw new InvalidOperationException("Inner TLS already active.");
        SslStream outer = _sslStream ?? throw new ObjectDisposedException(nameof(VmConnectTransport));
        VmmsPeerVerifier.VerifyEstablishedLoopbackPeer(_localPort, _verifiedVmmsPid);

        var innerSsl = new SslStream(outer, leaveInnerStreamOpen: true);
        var innerOptions = new SslClientAuthenticationOptions
        {
            TargetHost = HvRdpLimits.LoopbackHost,
            AllowTlsResume = false,
            EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
            CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
            RemoteCertificateValidationCallback = static (_, cert, chain, _) =>
            {
                ReleaseChainElements(chain, cert);
                return cert is not null;
            },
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
                $"Virtual machine inner TLS handshake failed: {ex.Message}",
                ex);
        }
    }

    public ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken)
    {
        if (_testReadStream is not null)
            return _testReadStream.ReadAsync(buffer, cancellationToken);

        Stream active = (Stream?)_innerSslStream ?? _sslStream ?? throw new ObjectDisposedException(nameof(VmConnectTransport));
        if (_readWorker is not { } worker)
            return active.ReadAsync(buffer, cancellationToken);

        if (cancellationToken.IsCancellationRequested)
            return ValueTask.FromCanceled<int>(cancellationToken);
        return ReadPinnedAsync(worker, active, buffer, cancellationToken);
    }

    public ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken)
        => Writer.WriteAsync(buffer, cancellationToken);

    internal ValueTask WriteMcsSendDataAsync(
        ushort userChannelId,
        ushort targetChannelId,
        ushort secFlags,
        ReadOnlyMemory<byte> clearPayload,
        IRdpSecurityLayer? securityLayer,
        CancellationToken cancellationToken)
        => Writer.WriteMcsSendDataAsync(userChannelId, targetChannelId, secFlags, clearPayload, securityLayer, cancellationToken);

    internal ValueTask WriteFastPathInputAsync(
        Memory.OutboundCommand cmd,
        IRdpSecurityLayer? securityLayer,
        IHvRdpPacketTap? packetTap,
        CancellationToken cancellationToken)
        => Writer.WriteFastPathInputAsync(cmd, securityLayer, packetTap, cancellationToken);

    public void Abort()
    {
        Socket? socket = Volatile.Read(ref _socket);
        if (socket is null)
            return;

        if (Volatile.Read(ref _usedLiveWorkers) != 0)
        {
            Memory.WorkerReaper.Post(() => AbortSocketCore(socket));
            return;
        }

        AbortSocketCore(socket);
    }

    private static void AbortSocketCore(Socket socket)
    {
        try { socket.Shutdown(SocketShutdown.Both); } catch { }
        try { socket.Close(); } catch { }
    }

    private void DisposeStreamsCore()
    {
        try { _innerSslStream?.Dispose(); } catch { }
        try { _sslStream?.Dispose(); } catch { }
        try { _networkStream?.Dispose(); } catch { }
        try { _socket?.Dispose(); } catch { }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        Abort();
        await Writer.DisposeAsync().ConfigureAwait(false);

        TransportIoWorker? readWorker;
        TransportIoWorker? writeWorker;
        lock (_workerGate)
        {
            readWorker = _readWorker;
            writeWorker = _writeWorker;
            _readWorker = null;
            _writeWorker = null;
        }

        if (readWorker is not null || writeWorker is not null)
        {
            await Memory.WorkerReaper.RunAsync(() =>
            {
                readWorker?.Dispose();
                if (writeWorker is not null)
                {
                    try
                    {
                        writeWorker.RunAsync(() =>
                        {
                            DisposeStreamsCore();
                            return 0;
                        }).GetAwaiter().GetResult();
                    }
                    catch
                    {
                        DisposeStreamsCore();
                    }
                    writeWorker.Dispose();
                }
            }).ConfigureAwait(false);
        }
        else
        {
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
        }
    }
}

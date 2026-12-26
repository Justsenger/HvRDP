using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using HvRDP.Transport;
using static HvRDP.Tests.TransportSecurity.OfflineIo;

namespace HvRDP.Tests.TransportSecurity;

[TestClass]
public sealed class NestedTlsTests
{
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_sslStream")]
    private static extern ref SslStream? Outer(VmConnectTransport owner);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_innerSslStream")]
    private static extern ref SslStream? Inner(VmConnectTransport owner);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_socket")]
    private static extern ref Socket? SocketField(VmConnectTransport owner);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_networkStream")]
    private static extern ref NetworkStream? Network(VmConnectTransport owner);

    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "ReleaseChainElements")]
    private static extern void Release(VmConnectTransport? type, X509Chain? chain, X509Certificate? active);

    private static X509ChainPolicy LocalTrust(X509Certificate2 cert) => new()
    {
        TrustMode = X509ChainTrustMode.CustomRootTrust,
        CustomTrustStore = { cert },
        DisableCertificateDownloads = true,
        RevocationMode = X509RevocationMode.NoCheck
    };

    private static X509Certificate2 ServerCertificate()
    {
        // Windows Schannel needs a key container. Import a fresh in-memory PFX
        // without PersistKeySet and release the temporary key with the certificate.
        using var generated = CertificateTests.LocalCertificate();
        byte[] pfx = generated.Export(X509ContentType.Pfx);
        try { return X509CertificateLoader.LoadPkcs12(pfx, null, X509KeyStorageFlags.UserKeySet); }
        finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(pfx); }
    }

    private static async Task JoinHandshake(Task server, Task client)
    {
        // Report an early handshake error even if its peer is still waiting for bytes.
        var first = await Task.WhenAny(server, client).WaitAsync(TimeSpan.FromSeconds(5));
        await first.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.WhenAll(server, client).WaitAsync(TimeSpan.FromSeconds(5));
    }

    // Only the ephemeral IPv4 pair is used. The production owner receives the
    // authenticated streams for its real read, write, abort and disposal paths.
    private static async Task WithTunnel(
        Func<VmConnectTransport, ObservedSsl, SslStream, SslServerAuthenticationOptions, Task> test)
    {
        using var cert = ServerCertificate();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start(1);
        using var local = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true };
        var accepting = listener.AcceptTcpClientAsync();
        await local.ConnectAsync((IPEndPoint)listener.LocalEndpoint).WaitAsync(TimeSpan.FromSeconds(5));
        using var remote = await accepting.WaitAsync(TimeSpan.FromSeconds(5));
        listener.Stop();
        remote.NoDelay = true;
        using var peer = new SslStream(remote.GetStream(), false);
        using var outer = new ObservedSsl(local.GetStream(), false);
        var serverOptions = new SslServerAuthenticationOptions
        {
            ServerCertificateContext = SslStreamCertificateContext.Create(cert, null, offline: true),
            EnabledSslProtocols = SslProtocols.Tls12,
            AllowTlsResume = false
        };
        var clientOptions = new SslClientAuthenticationOptions
        {
            TargetHost = "localhost",
            CertificateChainPolicy = LocalTrust(cert),
            EnabledSslProtocols = SslProtocols.Tls12,
            AllowTlsResume = false
        };
        var serverHandshake = peer.AuthenticateAsServerAsync(serverOptions, default);
        var clientHandshake = outer.AuthenticateAsClientAsync(clientOptions, default);
        await JoinHandshake(serverHandshake, clientHandshake).WaitAsync(TimeSpan.FromSeconds(5));
        var owner = new VmConnectTransport();
        SocketField(owner) = local.Client;
        Network(owner) = local.GetStream();
        Outer(owner) = outer;
        try
        {
            await test(owner, outer, peer, serverOptions).WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            await Close(owner);
            outer.Attempt?.Dispose();
        }
    }

    [TestMethod]
    [DataRow(1)]
    [DataRow(2)]
    [DataRow(5)]
    [DataRow(16384)]
    [DataRow(65517)]
    public async Task ActivationRejectsAnyPreReadBeforeInnerUpgrade(int trailing)
    {
        byte[] confirm = Convert.FromHexString("030000130ED00000123400020F080001000000");
        byte[] data = [.. confirm, .. new byte[trailing]];
        data[confirm.Length] = 0x16;
        using var wire = new FragmentStream(data, 65536);
        var run = Open(wire, wire);
        try
        {
            var router = new InboundRouter(run, _ => null, () => Assert.Fail());
            var ex = await Reject(RdpHandshake.ActivateAsync(run, router, new UpdateLog(), false, default))
                .WaitAsync(TimeSpan.FromSeconds(5));
            StringAssert.Contains(ex.Message, $"{trailing} unconsumed");
            Assert.AreEqual(trailing, run.Reader.UnreadByteCount);
            Assert.AreEqual(19L, wire.Length);
            Assert.IsNull(Inner(run.Transport));
        }
        finally { await Close(run); }
    }

    [TestMethod]
    public async Task CleanConfirmReachesMissingOuterGuard()
    {
        using var wire = new FragmentStream(Convert.FromHexString("030000130ED00000123400020F080001000000"), 1);
        var run = Open(wire, wire);
        try
        {
            var router = new InboundRouter(run, _ => null, () => Assert.Fail());
            await Fails<ObjectDisposedException>(RdpHandshake.ActivateAsync(run, router, new UpdateLog(), false, default))
                .WaitAsync(TimeSpan.FromSeconds(5));
            Assert.AreEqual(0, run.Reader.UnreadByteCount);
            Assert.AreEqual(19L, wire.Length);
        }
        finally { await Close(run); }
    }

    [TestMethod]
    public async Task OuterOptionsRequireFreshSessionAndFailClosedWithoutCertificate()
    {
        var owner = new VmConnectTransport();
        try
        {
            var options = owner.CreateVmmsTlsOptions();
            Assert.IsFalse(options.AllowTlsResume);
            Assert.AreEqual("127.0.0.1", options.TargetHost);
            Assert.AreEqual(SslProtocols.Tls12 | SslProtocols.Tls13, options.EnabledSslProtocols);
            Assert.IsNotNull(options.RemoteCertificateValidationCallback);
            Assert.IsFalse(options.RemoteCertificateValidationCallback(owner, null, null,
                SslPolicyErrors.RemoteCertificateNotAvailable));
            Assert.IsTrue(owner.ServerCertificateDer.IsEmpty);
            Assert.IsTrue(owner.ServerPublicKey.IsEmpty);
        }
        finally { await Close(owner); }
        await Fails<ObjectDisposedException>(owner.UpgradeInnerTlsAsync(default)).WaitAsync(TimeSpan.FromSeconds(5));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void ChainResetReleasesCopiesAndPreservesActiveCertificate(bool activeIsElement)
    {
        using var cert = CertificateTests.LocalCertificate();
        using var chain = new X509Chain { ChainPolicy = LocalTrust(cert) };
        Assert.IsTrue(chain.Build(cert));
        using var element = chain.ChainElements[0].Certificate;
        Assert.AreNotSame(cert, element);
        var active = activeIsElement ? element : cert;
        Release(null, chain, active);
        Assert.AreEqual(0, chain.ChainElements.Count);
        Assert.AreNotEqual(IntPtr.Zero, active.Handle);
        Assert.AreEqual(activeIsElement, element.Handle != IntPtr.Zero);
        Release(null, chain, active);
        Release(null, null, active);
        Assert.AreEqual(cert.Thumbprint, active.Thumbprint);
    }

    [TestMethod]
    [DataRow("eof")]
    [DataRow("invalid-record")]
    [DataRow("cancel")]
    public Task FailedInnerAttemptIsReleasedAndNeverPublished(string mode) =>
        WithTunnel(async (owner, outer, peer, _) =>
        {
            var upgrade = OfflineSource.NewUpgrade(outer);
            using var stop = new CancellationTokenSource();
            Task handshake = upgrade.UpgradeInnerTlsAsync(stop.Token);
            byte[] hello = new byte[8192];
            int count = await peer.ReadAsync(hello).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.IsTrue(count > 0);
            Assert.AreEqual((byte)0x16, hello[0]);
            if (mode == "cancel")
            {
                stop.Cancel();
                await Fails<OperationCanceledException>(handshake).WaitAsync(TimeSpan.FromSeconds(5));
            }
            else
            {
                if (mode == "invalid-record")
                    await peer.WriteAsync("invalid record"u8.ToArray()).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
                await peer.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(5));
                var ex = await Reject(handshake, HvRdpErrorCode.TlsHandshakeFailed).WaitAsync(TimeSpan.FromSeconds(5));
                Assert.IsTrue(ex.InnerException is AuthenticationException or IOException);
            }
            Assert.IsNull(upgrade.Inner);
            Assert.IsNotNull(outer.Attempt);
            Assert.IsTrue(outer.Attempt.Released);
            Assert.IsFalse(outer.Released);
            await Close(owner);
            Assert.IsTrue(outer.Released);
            Assert.IsFalse(Network(owner)!.CanRead);
        }).WaitAsync(TimeSpan.FromSeconds(5));

    [TestMethod]
    public Task MissingInnerCertificateRejectsAndResetsChain() =>
        WithTunnel(async (owner, outer, peer, options) =>
        {
            var upgrade = OfflineSource.NewUpgrade(outer);
            using var stop = new CancellationTokenSource();
            stop.Cancel();
            await Fails<OperationCanceledException>(upgrade.UpgradeInnerTlsAsync(stop.Token))
                .WaitAsync(TimeSpan.FromSeconds(5));
            var callback = outer.Attempt?.Options?.RemoteCertificateValidationCallback;
            Assert.IsNotNull(callback);
            using var cert = CertificateTests.LocalCertificate();
            using var chain = new X509Chain { ChainPolicy = LocalTrust(cert) };
            Assert.IsTrue(chain.Build(cert));
            using var element = chain.ChainElements[0].Certificate;
            Assert.IsFalse(callback(owner, null, chain, SslPolicyErrors.RemoteCertificateNotAvailable));
            Assert.AreEqual(0, chain.ChainElements.Count);
            Assert.AreEqual(IntPtr.Zero, element.Handle);
            Assert.IsTrue(outer.Attempt!.Released);
            Assert.IsFalse(outer.Released);
        }).WaitAsync(TimeSpan.FromSeconds(5));

    [TestMethod]
    public Task NestedRoundTripReleasesBothStreamsAndSocket() =>
        WithTunnel(async (owner, outer, peer, options) =>
        {
            var upgrade = OfflineSource.NewUpgrade(outer);
            using var endpoint = new SslStream(peer, true);
            await JoinHandshake(endpoint.AuthenticateAsServerAsync(options, default),
                upgrade.UpgradeInnerTlsAsync(default)).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.IsNotNull(upgrade.Inner);
            Assert.IsTrue(upgrade.Inner.IsAuthenticated);
            Assert.AreSame(outer.Attempt, upgrade.Inner);
            Inner(owner) = upgrade.Inner;
            await Fails<InvalidOperationException>(owner.UpgradeInnerTlsAsync(default)).WaitAsync(TimeSpan.FromSeconds(5));
            await owner.WriteAsync(new byte[] { 1, 2, 3 }, default).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            byte[] received = new byte[3];
            await endpoint.ReadExactlyAsync(received).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.AreEqual("010203", Convert.ToHexString(received));
            await endpoint.WriteAsync(new byte[] { 0, 3, 5 }).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            var frame = await new TransportReadBuffer().ReadNextPduAsync(owner, false, default)
                .WaitAsync(TimeSpan.FromSeconds(5));
            Assert.AreEqual("000305", Convert.ToHexString(frame.Span));
            var socketHandle = SocketField(owner)!.SafeHandle;
            await Close(owner);
            await Close(owner);
            Assert.IsTrue(socketHandle.IsClosed);
            Assert.IsTrue(outer.Released);
            Assert.IsTrue(upgrade.Inner.Released);
            Assert.IsFalse(Network(owner)!.CanWrite);
        }).WaitAsync(TimeSpan.FromSeconds(5));

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task SilentLoopbackReadExitsOnAbortOrDispose(bool abortFirst) =>
        WithTunnel(async (owner, outer, peer, options) =>
        {
            var pending = new TransportReadBuffer().TryReadNextFramedPduOrEofAsync(owner, default);
            Assert.IsFalse(pending.IsCompleted);
            if (abortFirst) owner.Abort();
            else await Close(owner);
            try
            {
                var result = await pending.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.IsTrue(result.Frame.IsEmpty);
            }
            catch (IOException) when (SocketField(owner)!.SafeHandle.IsClosed) { }
            catch (ObjectDisposedException) when (SocketField(owner)!.SafeHandle.IsClosed) { }
            await Close(owner);
            Assert.IsTrue(outer.Released);
        }).WaitAsync(TimeSpan.FromSeconds(5));
}

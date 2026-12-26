using System.Net.Security;
using System.Net.Sockets;
using System.Reflection;
using HvRDP.Channels;
using HvRDP.Memory;
using HvRDP.Security;
using HvRDP.Transport;

namespace HvRDP.Tests;

[TestClass]
public sealed class ConnectionLifetimeTests
{
    private const BindingFlags Fields = BindingFlags.NonPublic | BindingFlags.Instance;

    private static T Read<T>(object owner, string field) =>
        (T)owner.GetType().GetField(field, Fields)!.GetValue(owner)!;

    [TestMethod, DoNotParallelize]
    public async Task EachRunClosesItsOwnHandlesBeforeReturningWithoutCollection()
    {
        using var stop = new CancellationTokenSource();
        var options = new HvRdpSessionOptions { VmId = Guid.NewGuid() };
        for (int i = 0; i < 512; i++)
        {
            using var compositor = new FrameCompositor();
            await using var run = new ConnectionRun(options, stop.Token);
            run.Open(null);
            run.RegisterFrameBuffer(compositor, static () => { }, static _ => { });
            run.Channels.BindServerChannelIds([1004]);
            var channel = Read<FbrBasicChannel>(run, "_frameBuffer");
            var stopHandle = Read<EventWaitHandle>(run, "_stop").SafeWaitHandle;
            var lifetime = run.Lifetime.Token.WaitHandle.SafeWaitHandle;
            var writer = Read<SemaphoreSlim>(run.Writer, "_writeLock").AvailableWaitHandle.SafeWaitHandle;
            var channelStop = Read<EventWaitHandle>(channel, "_channelStop").SafeWaitHandle;
            Assert.IsFalse(channelStop.IsClosed || stopHandle.IsClosed || lifetime.IsClosed || writer.IsClosed);
            Assert.IsTrue(run.Outbound.TryEnqueueScanCode(30, false, true));
            if ((i & 1) == 0) run.CloseChannels();
            await run.DisposeAsync();
            await run.DisposeAsync();
            Assert.IsTrue(stopHandle.IsClosed && lifetime.IsClosed && writer.IsClosed);
            Assert.IsFalse(await run.Outbound.WaitToReadAsync(default));
            Assert.IsTrue(channelStop.IsClosed);
            channel.OnClose();
            Assert.AreEqual(0, run.Outbound.Count);
            Assert.IsFalse(run.Outbound.TryEnqueueScanCode(30, false, false));
            Assert.AreEqual((ushort)0, run.Dynamic.StaticChannelId);
            Assert.ThrowsExactly<ObjectDisposedException>(() => run.Open(null));
        }
    }

    [TestMethod]
    public async Task UnauthenticatedTlsStreamsAndNativeCredentialsReleaseOnEarlyExit()
    {
        for (int i = 0; i < 128; i++)
        {
            await using var transport = new VmConnectTransport();
            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            var handle = socket.SafeHandle;
            typeof(VmConnectTransport).GetField("_socket", Fields)!.SetValue(transport, socket);
            using var stream = new MemoryStream();
            using var outer = new SslStream(stream, leaveInnerStreamOpen: false);
            // An unauthenticated SslStream cannot act as duplex input for a second TLS layer.
            using var innerStream = new MemoryStream();
            using var inner = new SslStream(innerStream, leaveInnerStreamOpen: false);
            typeof(VmConnectTransport).GetField("_sslStream", Fields)!.SetValue(transport, outer);
            typeof(VmConnectTransport).GetField("_innerSslStream", Fields)!.SetValue(transport, inner);
            using var client = new CredSspClient();
            client.AcquireCredentials();
            Assert.IsTrue(Read<bool>(client, "_hasCredentials"));
            client.Dispose();
            client.Dispose();
            Assert.IsFalse(Read<bool>(client, "_hasCredentials"));
            Assert.ThrowsExactly<ObjectDisposedException>(client.AcquireCredentials);
            await transport.DisposeAsync();
            Assert.IsTrue(handle.IsClosed);
            Assert.IsFalse(stream.CanRead);
            Assert.IsFalse(innerStream.CanRead);
        }
    }

    [TestMethod, DoNotParallelize]
    public async Task AuthenticatedLoopbackTlsAndSessionTeardownLeaveNoFinalizableHandles()
    {
        using var rsa = System.Security.Cryptography.RSA.Create(2048);
        var req = new System.Security.Cryptography.X509Certificates.CertificateRequest(
            "CN=localhost", rsa, System.Security.Cryptography.HashAlgorithmName.SHA256,
            System.Security.Cryptography.RSASignaturePadding.Pkcs1);
        using var cert = req.CreateSelfSigned(DateTimeOffset.Now.AddDays(-1), DateTimeOffset.Now.AddDays(1));
        using var pfx = System.Security.Cryptography.X509Certificates.X509CertificateLoader.LoadPkcs12(
            cert.Export(System.Security.Cryptography.X509Certificates.X509ContentType.Pfx), null);

        static int Handles()
        {
            using var p = System.Diagnostics.Process.GetCurrentProcess();
            return p.HandleCount;
        }

        async Task OneTlsCycleAsync()
        {
            using var listener = new TcpListener(System.Net.IPAddress.Loopback, 0);
            listener.Start();
            int port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
            var serverTask = Task.Run(async () =>
            {
                using var srvSock = await listener.AcceptSocketAsync();
                await using var srvNet = new NetworkStream(srvSock, ownsSocket: false);
                await using var srvSsl = new SslStream(srvNet, leaveInnerStreamOpen: false);
                await srvSsl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificate = pfx,
                    AllowTlsResume = false,
                });
                byte[] buf = new byte[1];
                try { _ = await srvSsl.ReadAsync(buf); } catch { }
            });

            using var cliSock = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            await cliSock.ConnectAsync(System.Net.IPAddress.Loopback, port);
            await using var cliNet = new NetworkStream(cliSock, ownsSocket: false);
            await using var cliSsl = new SslStream(cliNet, leaveInnerStreamOpen: false);
            await cliSsl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = "127.0.0.1",
                AllowTlsResume = false,
                CertificateRevocationCheckMode = System.Security.Cryptography.X509Certificates.X509RevocationMode.NoCheck,
                RemoteCertificateValidationCallback = static (_, c, ch, _) =>
                {
                    if (c is null) return false;
                    _ = c.GetPublicKey();
                    _ = c.Export(System.Security.Cryptography.X509Certificates.X509ContentType.Cert);
                    return true;
                }
            });
            try { cliSock.Shutdown(SocketShutdown.Both); } catch { }
            try { cliSock.Close(); } catch { }
            await cliSsl.DisposeAsync();
            await serverTask;
            listener.Stop();
        }

        async Task OneHardwareSessionCycleAsync()
        {
            using var pipe = new MemoryStream();
            await using var sess = new HvRdpSession(new()
            {
                VmId = Guid.NewGuid(),
                EnhancedMode = true,
                Width = 640,
                Height = 480,
                ForceSoftwareRendering = false,
            });
            _ = await sess.Runtime.Graphics.GetWorker().InvokeAsync(static () => 1);
            sess.Runtime.StartCore(() => (pipe, Stream.Null));
            await sess.DisposeAsync();
        }

        for (int w = 0; w < 5; w++)
        {
            await OneTlsCycleAsync();
            await OneHardwareSessionCycleAsync();
        }

        // Model G-03 directly: sample process handle count immediately after cycle 0
        // and immediately after cycle 50 without any external caller GC.
        await OneTlsCycleAsync();
        await OneHardwareSessionCycleAsync();
        int cycle0Handles = Handles();

        for (int i = 1; i <= 50; i++)
        {
            await OneTlsCycleAsync();
            await OneHardwareSessionCycleAsync();
        }
        int cycle50Handles = Handles();
        Assert.IsLessThanOrEqualTo(cycle0Handles, cycle50Handles,
            $"Expected zero handle growth from cycle 0 to cycle 50 (cycle0={cycle0Handles}, cycle50={cycle50Handles}).");
    }
}

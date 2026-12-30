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
            var srvWorker = new TransportIoWorker("HvRDP test TLS server");
            var cliWorker = new TransportIoWorker("HvRDP test TLS client");
            try
            {
                using var listener = new TcpListener(System.Net.IPAddress.Loopback, 0);
                int port = await srvWorker.RunAsync(() =>
                {
                    listener.Start();
                    return ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
                });
                var serverTask = srvWorker.RunAsync(() =>
                {
                    using var srvSock = listener.AcceptSocket();
                    using var srvNet = new NetworkStream(srvSock, ownsSocket: false);
                    using var srvSsl = new SslStream(srvNet, leaveInnerStreamOpen: false);
                    srvSsl.AuthenticateAsServer(new SslServerAuthenticationOptions
                    {
                        ServerCertificate = pfx,
                        AllowTlsResume = false,
                    });
                    Span<byte> buf = stackalloc byte[1];
                    try { _ = srvSsl.Read(buf); } catch { }
                    return 0;
                });

                await cliWorker.RunAsync(() =>
                {
                    using var cliSock = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                    cliSock.Connect(System.Net.IPAddress.Loopback, port);
                    using var cliNet = new NetworkStream(cliSock, ownsSocket: false);
                    using var cliSsl = new SslStream(cliNet, leaveInnerStreamOpen: false);
                    cliSsl.AuthenticateAsClient(new SslClientAuthenticationOptions
                    {
                        TargetHost = "127.0.0.1",
                        AllowTlsResume = false,
                        CertificateRevocationCheckMode = System.Security.Cryptography.X509Certificates.X509RevocationMode.NoCheck,
                        RemoteCertificateValidationCallback = static (_, c, _, _) =>
                        {
                            if (c is null) return false;
                            _ = c.GetPublicKey();
                            _ = c.Export(System.Security.Cryptography.X509Certificates.X509ContentType.Cert);
                            return true;
                        }
                    });
                    try { cliSock.Shutdown(SocketShutdown.Both); } catch { }
                    try { cliSock.Close(); } catch { }
                    return 0;
                });
                await serverTask;
                await srvWorker.RunAsync(() => { listener.Stop(); return 0; });
            }
            finally
            {
                await WorkerReaper.RunAsync(() =>
                {
                    cliWorker.Dispose();
                    srvWorker.Dispose();
                });
            }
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

        // Process-wide handle counts can step up through the first 30 cycles
        // even when the CLR worker count is constant. Warm the real workload
        // and check session-owned resources on every pass before sampling.
        for (int w = 0; w < 40; w++)
        {
            await OneTlsCycleAsync();
            await OneHardwareSessionCycleAsync();
            Assert.AreEqual(0L, FrameLeasePool.ActiveLeases);
            Assert.AreEqual(0L, FrameLeasePool.ActiveUnmanagedAllocations);
        }

        // Model G-03 across 50 full cycles while bounding process-wide CLR ThreadPool worker hill-climbing
        // (+/- 1..2 worker threads = +/- 2..4 handles) independently from any monotonic per-cycle handle leak.
        var samples = new List<int>(6) { Handles() };
        var workers = new List<int>(6) { ThreadPool.ThreadCount };
        var baselineAssemblies = AppDomain.CurrentDomain.GetAssemblies();
        var loaded = new List<int>(6) { baselineAssemblies.Length };

        for (int i = 1; i <= 50; i++)
        {
            await OneTlsCycleAsync();
            await OneHardwareSessionCycleAsync();
            if (i % 10 == 0)
            {
                samples.Add(Handles());
                workers.Add(ThreadPool.ThreadCount);
                loaded.Add(AppDomain.CurrentDomain.GetAssemblies().Length);
            }
        }

        var additions = AppDomain.CurrentDomain.GetAssemblies().Except(baselineAssemblies)
            .Select(assembly => assembly.GetName().Name);
        Console.WriteLine($"New assemblies [{string.Join(", ", additions)}]");
        string series = string.Join(", ", samples);
        Console.WriteLine($"Handles [{series}], workers [{string.Join(", ", workers)}], assemblies [{string.Join(", ", loaded)}]");
        double slope = samples.Select((count, idx) => (10.0 * idx - 25.0) * count).Sum() / 1750.0;
        Assert.IsTrue(
            samples[^1] - samples[0] <= 4 && slope <= 0.08,
            $"Expected zero per-cycle handle leak across 50 cycles (samples=[{series}], slope={slope:F4}).");
    }
}

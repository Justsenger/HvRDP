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
}

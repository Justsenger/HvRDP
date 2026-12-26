using System.Buffers.Binary;
using System.Threading.Channels;
using HvRDP.Channels;
using HvRDP.Memory;
using HvRDP.Transport;

namespace HvRDP.Tests;

[TestClass]
public sealed class RuntimeBoundaryTests
{
    private static HvRdpSessionOptions Options => new()
    {
        VmId = Guid.NewGuid(),
        EnhancedMode = true,
        ForceSoftwareRendering = true
    };

    [TestMethod]
    public async Task DynamicMessageReservesOneSlotOrNoneAndReassemblesAfterWrite()
    {
        await using var run = new ConnectionRun(Options, default);
        using var wire = new MemoryStream();
        run.Open((Stream.Null, wire));
        run.UserId = 1007;
        run.Channels.BindServerChannelIds([1004]);
        byte[] payload = new byte[1024 * 1024];
        new Random(17).NextBytes(payload);
        byte[] original = payload.ToArray();
        for (int i = 1; i < HvRdpLimits.InputQueueCapacity; i++)
            Assert.IsTrue(run.Outbound.TryEnqueueScanCode(30, false, true));

        run.Dynamic.SendDynamicData(7, payload);
        Assert.AreEqual(HvRdpLimits.InputQueueCapacity, run.Outbound.Count);
        var failure = Assert.ThrowsExactly<HvRdpProtocolException>(() => run.Dynamic.SendDynamicData(8, payload));
        Assert.AreEqual(HvRdpErrorCode.QuotaExceeded, failure.ErrorCode);
        Array.Clear(payload);
        for (int i = 1; i < HvRdpLimits.InputQueueCapacity; i++)
        {
            Assert.IsTrue(run.Outbound.TryDequeue(out var input));
            Assert.AreEqual(OutboundItem.Operation.Input, input.Kind);
        }

        Assert.IsTrue(run.Outbound.TryDequeue(out var message));
        Assert.AreEqual(OutboundItem.Operation.DynamicChannelWrite, message.Kind);
        Assert.AreEqual(0, run.Outbound.Count);
        Assert.AreEqual(0L, wire.Length);
        await run.WriteChannelAsync(message, default);
        VerifyWire(wire.ToArray(), original);
    }

    private static void VerifyWire(ReadOnlySpan<byte> wire, byte[] original)
    {
        int fragments = 0;
        using var received = new MemoryStream();
        while (!wire.IsEmpty)
        {
            int length = BinaryPrimitives.ReadUInt16BigEndian(wire[2..]);
            Assert.AreEqual((ushort)1004, BinaryPrimitives.ReadUInt16BigEndian(wire[10..]));
            var chunk = wire[..length][((wire[13] & 128) == 0 ? 14 : 15)..];
            Assert.AreEqual(chunk.Length - 8, BinaryPrimitives.ReadInt32LittleEndian(chunk));
            Assert.AreEqual(3u, BinaryPrimitives.ReadUInt32LittleEndian(chunk[4..]));
            var data = chunk[8..];
            Assert.IsLessThanOrEqualTo(StaticChannelMux.ChannelChunkLength, data.Length);
            Assert.AreEqual((byte)7, data[1]);
            if (fragments++ == 0)
            {
                Assert.AreEqual(2, data[0] >> 4);
                Assert.AreEqual(original.Length, BinaryPrimitives.ReadInt32LittleEndian(data[2..]));
                received.Write(data[6..]);
            }
            else
            {
                Assert.AreEqual(3, data[0] >> 4);
                received.Write(data[2..]);
            }
            wire = wire[length..];
        }
        Assert.IsGreaterThan(HvRdpLimits.InputQueueCapacity, fragments);
        Assert.IsTrue(received.ToArray().AsSpan().SequenceEqual(original));
    }

    [TestMethod]
    [DataRow(nameof(ReconnectReason.QualityChanged))]
    [DataRow(nameof(ReconnectReason.DesktopBudgetFallback))]
    [DataRow(nameof(ReconnectReason.GraphicsDeviceLost))]
    [DataRow(nameof(ReconnectReason.VideoDecoderFailed))]
    public async Task ReconnectReplacesEveryBindingAndPreservesLastResize(string cause)
    {
        var reason = Enum.Parse<ReconnectReason>(cause);
        await using var session = new HvRdpSession(Options);
        var runtime = session.Runtime;
        int connections = 0;
        session.Connected += _ => connections++;
        runtime.OnConnectedInternal(new(true, true, true, 0));
        var endpoints = (session.Input, session.Clipboard, session.AudioOutput, session.AudioInput);
        var previous = runtime.Run;
        previous.Open((Stream.Null, Stream.Null));
        var token = previous.Lifetime.Token;
        previous.Channels.BindServerChannelIds([1004]);
        previous.UserId = previous.IoId = previous.MessageId = 1007;
        previous.ShareId = previous.LastError = previous.ObservedCodecs = 123;
        previous.SetInputFlags(0x1bd);
        previous.SetMetrics(500, 20, 10);
        previous.LoginPending = previous.LocalScale = 1;
        previous.CapsEvents.Enqueue((81, true));
        Assert.IsTrue(session.Input.RequestResize(1920, 1080));
        previous.Dynamic.SendDynamicData(1, new byte[8192]);
        Assert.IsTrue(session.Input.RequestResize(3840, 2160, 150));
        previous.Dynamic.SendDynamicData(2, [11, 12]);
        previous.CloseChannels();

        Assert.IsTrue(await runtime.PrepareNextAsync(reason));
        var next = runtime.Run;
        Assert.AreNotSame(previous, next);
        Assert.IsTrue(token.IsCancellationRequested);
        Assert.IsFalse(next.Lifetime.IsCancellationRequested);
        Assert.AreNotSame(previous.Channels, next.Channels);
        Assert.AreNotSame(previous.Dynamic, next.Dynamic);
        Assert.AreNotSame(previous.Reader, next.Reader);
        Assert.AreNotSame(previous.AutoDetect, next.AutoDetect);
        Assert.IsFalse(previous.Outbound.TryEnqueueScanCode(30, false, true));
        Assert.AreEqual(0, previous.Outbound.Count);
        Assert.AreEqual(0, next.Outbound.Count);
        Assert.IsNull(next.Security);
        Assert.AreEqual(0, next.UserId | next.IoId | next.MessageId | next.Dynamic.StaticChannelId);
        Assert.AreEqual(0u, next.ShareId | next.LastError | next.GraphicsVersion | next.ObservedCodecs);
        Assert.AreEqual(0, next.InputFlags | next.LocalScale | next.LoginPending | next.CapsEvents.Count);
        Assert.AreEqual(0u, next.Bandwidth | next.AverageRtt | next.BaseRtt);
        var size = DispChannel.FitDesktop(0, 3840, 2160, false, reason == ReconnectReason.DesktopBudgetFallback);
        Assert.AreEqual(size, (next.Options.Width, next.Options.Height));
        Assert.AreEqual(150u, next.Options.DesktopScale);
        runtime.OnConnectedInternal(new(true, true, true, 0));
        Assert.AreEqual(1, connections);
        Assert.AreEqual(endpoints, (session.Input, session.Clipboard, session.AudioOutput, session.AudioInput));
    }

    [TestMethod]
    public async Task ReleasingRetainedSlotPublishesLastPendingFrameWithoutAnotherUpdate()
    {
        await using var session = new HvRdpSession(Options);
        var runtime = session.Runtime;
        runtime.OnConnectedInternal(new(true, true, true, 0));
        var updates = runtime.CreateUpdates();
        var frames = Channel.CreateUnbounded<HvRdpFrame>();
        session.FrameReceived += frame => frames.Writer.TryWrite(frame.Retain());
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var dispatcher = runtime.RunDispatcherLoopAsync(stop.Token);
        var retained = new List<HvRdpFrame>();
        try
        {
            for (byte i = 1; i < HvRdpLimits.FramePoolSlots; i++)
            {
                Paint(i);
                retained.Add(await frames.Reader.ReadAsync(stop.Token));
            }

            // LoginCompleted is drained after the dispatcher has tried to publish the pending frame.
            var drained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            session.LoginCompleted += () => drained.TrySetResult();
            updates.OnSurfaceFrameMarker(true, 9);
            updates.OnSurfaceBits(new(0, 0, 1, 1, 32, 0, 1, 1, new byte[] { 99, 0, 0, 255 }));
            Interlocked.Exchange(ref runtime.Run.LoginPending, 1);
            updates.OnSurfaceFrameMarker(false, 9);
            await drained.Task.WaitAsync(stop.Token);
            Assert.IsFalse(frames.Reader.TryPeek(out _));
            retained[0].Dispose();
            using var last = await frames.Reader.ReadAsync(stop.Token);
            Assert.AreEqual((byte)99, last.Pixels[0]);
            Assert.IsGreaterThan(retained[^1].Sequence, last.Sequence);
        }
        finally
        {
            await stop.CancelAsync();
            try { await dispatcher; } catch (OperationCanceledException) { }
            foreach (var held in retained) held.Dispose();
            while (frames.Reader.TryRead(out var frame)) frame.Dispose();
        }

        void Paint(byte value)
        {
            updates.OnSurfaceBits(new(0, 0, 1, 1, 32, 0, 1, 1, new byte[] { value, 0, 0, 255 }));
            updates.OnSurfaceBatchEnd();
        }
    }
}

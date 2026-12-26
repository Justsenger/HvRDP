using System.Threading.Tasks.Sources;
using HvRDP.Memory;
using HvRDP.Protocol;
using HvRDP.Security;
using HvRDP.Transport;

namespace HvRDP.Tests;

[TestClass]
public sealed class SteadyStateAllocationTests
{
    private static readonly OutboundCommand[] Inputs =
    [
        new() { Kind = OutboundCommandKind.ScanCode, Code = 30, Down = true },
        new() { Kind = OutboundCommandKind.ScanCode, Code = 30 },
        new() { Kind = OutboundCommandKind.UnicodeKey, Code = 0x4E2D, Down = true },
        new() { Kind = OutboundCommandKind.AbsolutePointer, X = 71, Y = 19 },
        new() { Kind = OutboundCommandKind.RelativePointer, DeltaX = -3, DeltaY = 34, Wheel = -120 },
        new() { Kind = OutboundCommandKind.AbsolutePointer, Button = HvRdpPointerButton.XButton1, Down = true },
        new() { Kind = OutboundCommandKind.PauseKey },
        new() { Kind = OutboundCommandKind.KeyboardSync, Toggles = 3 },
    ];

    private static StandardRdpSecurity Security(bool server = false) =>
        new(StandardRdpSecurity.EncryptionMethod128Bit, StandardRdpSecurity.EncryptionLevelHigh,
            new byte[32], new byte[32], isServerSide: server);

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void InputEncodingAllocatesNoBytesAcrossKeyUpdates(bool encrypted)
    {
        var security = encrypted ? Security() : null;
        var reference = encrypted ? Security() : null;
        Span<byte> buffer = stackalloc byte[FastPathCodec.MaxInputBytes + 2];
        foreach (var cmd in Inputs)
        {
            buffer.Fill(0xCC);
            int written = FastPathCodec.EncodeInputCommand(cmd, buffer[1..^1], security);
            Assert.IsGreaterThan(0, written);
            Assert.IsTrue(FastPathCodec.EncodeInputCommand(cmd, reference).AsSpan().SequenceEqual(buffer.Slice(1, written)));
            Assert.AreEqual(0xCC, (int)buffer[0]);
            Assert.AreEqual(0xCC, (int)buffer[written + 1]);
        }

        static int Encode(Span<byte> dst, IRdpSecurityLayer? layer, int rounds)
        {
            int bytes = 0;
            for (int i = 0; i < rounds; i++)
                foreach (ref readonly var cmd in Inputs.AsSpan())
                    bytes += FastPathCodec.EncodeInputCommand(cmd, dst, layer);
            return bytes;
        }

        int expected = Encode(buffer, security, 1024);
        long start = GC.GetAllocatedBytesForCurrentThread();
        int actual = Encode(buffer, security, 8192);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - start;
        Assert.AreEqual(expected * 8, actual);
        Assert.AreEqual(0L, allocated);
    }

    [TestMethod]
    public void IdleToActiveQueueTransitionsReuseTheirWaitSource()
    {
        using var stop = new CancellationTokenSource();
        using var queue = new OutboundQueue();
        void Round()
        {
            var wait = queue.WaitToReadAsync(stop.Token);
            if (!queue.TryEnqueue(Inputs[3]) || !wait.IsCompletedSuccessfully ||
                !wait.GetAwaiter().GetResult() || !queue.TryDequeue(out _))
                throw new InvalidOperationException();
        }

        for (int i = 0; i < 256; i++) Round();
        long start = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 65536; i++) Round();
        long allocated = GC.GetAllocatedBytesForCurrentThread() - start;
        Assert.AreEqual(0L, allocated);
    }

    [TestMethod]
    public async Task CancellationAndCloseCannotAffectAFollowingWait()
    {
        using var queue = new OutboundQueue();
        using var stop = new CancellationTokenSource();
        var pending = queue.WaitToReadAsync(stop.Token).AsTask();
        stop.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => pending);
        var following = queue.WaitToReadAsync(default).AsTask();
        Assert.IsTrue(queue.TryEnqueue(Inputs[0]));
        Assert.IsTrue(await following.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.IsTrue(queue.TryDequeue(out _));
        var final = queue.WaitToReadAsync(default).AsTask();
        queue.Dispose();
        Assert.IsFalse(await final.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    // Force a real suspension, then resume inline so the thread allocation counter
    // covers both halves of the operation without including scheduler activity.
    private sealed class PausingStream : MemoryStream, IValueTaskSource<int>, IValueTaskSource
    {
        private ManualResetValueTaskSourceCore<int> _completion;

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            _completion.Reset();
            ReadOnlySpan<byte> packet = [0, 3, 0];
            packet.CopyTo(buffer.Span);
            return new(this, _completion.Version);
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            _completion.Reset();
            return new(this, _completion.Version);
        }

        internal void Complete() => _completion.SetResult(3);
        public int GetResult(short token) => _completion.GetResult(token);
        void IValueTaskSource.GetResult(short token) => _completion.GetResult(token);
        public ValueTaskSourceStatus GetStatus(short token) => _completion.GetStatus(token);
        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
            => _completion.OnCompleted(continuation, state, token, flags);
    }

    [TestMethod]
    public async Task SuspendedInputChannelAndReceiveReuseAsyncState()
    {
        using var stream = new PausingStream();
        await using var run = new ConnectionRun(new() { VmId = Guid.NewGuid() }, default);
        run.Open((stream, stream));
        run.UserId = 1007;
        run.IoId = 1003;
        run.ShareId = 123;
        void Round()
        {
            var read = run.Reader.ReadFrameAsync(run.Transport, default);
            if (read.IsCompleted) throw new InvalidOperationException();
            stream.Complete();
            if (read.GetAwaiter().GetResult().Frame.Length != 3) throw new InvalidOperationException();
            var write = run.Writer.WriteFastPathInputAsync(Inputs[3], null, null, default);
            if (write.IsCompleted) throw new InvalidOperationException();
            stream.Complete();
            write.GetAwaiter().GetResult();
            run.Acknowledge(10);
            if (!run.Outbound.TryDequeue(out var item)) throw new InvalidOperationException();
            var ack = run.WriteChannelAsync(item, default);
            if (ack.IsCompleted) throw new InvalidOperationException();
            stream.Complete();
            ack.GetAwaiter().GetResult();
        }

        for (int i = 0; i < 512; i++) Round();
        long start = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 16384; i++) Round();
        long allocated = GC.GetAllocatedBytesForCurrentThread() - start;
        Assert.AreEqual(0L, allocated);
    }

    private sealed class DelayedStream : MemoryStream
    {
        internal readonly TaskCompletionSource Resume = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Resume.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
            await base.WriteAsync(buffer, cancellationToken);
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task SharedPacketRemainsUnchangedUntilThePreviousWriteCompletes(bool encrypted)
    {
        using var stream = new DelayedStream();
        using var writer = new ConnectionWriter(() => stream);
        var security = encrypted ? Security() : null;
        var reference = encrypted ? Security() : null;
        byte[] payload = new byte[129];
        payload.AsSpan().Fill(0xBA);
        var first = writer.WriteFastPathInputAsync(Inputs[4], security, null, default);
        var next = writer.WriteMcsSendDataAsync(1007, 1004, 0, payload, security, default);
        Assert.IsFalse(first.IsCompleted);
        Assert.IsFalse(next.IsCompleted);
        stream.Resume.SetResult();
        await first;
        await next;
        byte[] input = FastPathCodec.EncodeInputCommand(Inputs[4], reference);
        byte[] body = reference?.WrapSlowPathPayload(0, payload) ?? payload;
        byte[] mcs = McsSession.BuildSendDataRequestTpkt(1007, 1004, body);
        CollectionAssert.AreEqual(input.Concat(mcs).ToArray(), stream.ToArray());
    }

    [TestMethod]
    public async Task SynchronousChannelAcksAndInputWritesAllocateNoBytes()
    {
        await using var run = new ConnectionRun(new() { VmId = Guid.NewGuid() }, default);
        run.Open((Stream.Null, Stream.Null));
        run.UserId = 1007;
        run.IoId = 1003;
        run.ShareId = 123;
        run.Channels.BindServerChannelIds([1004]);
        byte[] ack = new byte[20];

        void Send()
        {
            run.Acknowledge(10);
            run.Dynamic.SendDynamicData(7, ack);
            while (run.Outbound.TryDequeue(out var item))
                run.WriteChannelAsync(item, default).GetAwaiter().GetResult();
            run.Writer.WriteFastPathInputAsync(Inputs[3], null, null, default).GetAwaiter().GetResult();
        }

        for (int i = 0; i < 512; i++) Send();
        long start = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 16384; i++) Send();
        long allocated = GC.GetAllocatedBytesForCurrentThread() - start;
        Assert.AreEqual(0L, allocated);
    }

    [TestMethod]
    public async Task BufferedReceiveAndEncryptedPacketSlicesAllocateNoBytes()
    {
        using var input = new MemoryStream();
        for (int i = 0; i < 20000; i++) input.Write([0, 3, 0]);
        input.Position = 0;
        await using var transport = new VmConnectTransport(input, Stream.Null);
        var reader = new TransportReadBuffer();
        var sender = Security();
        var receiver = Security(true);
        byte[] wire = new byte[64];
        int Read()
        {
            var frame = reader.ReadFrameAsync(transport, default).GetAwaiter().GetResult().Frame;
            int size = sender.WrapFastPathInput(1, frame.Span, wire);
            ReadOnlyMemory<byte> packet = wire.AsMemory(2, size - 2);
            if (!receiver.TryReadFastPath((byte)(wire[0] >> 6), ref packet) || !packet.Span.SequenceEqual(frame.Span))
                throw new InvalidOperationException();
            size = sender.WrapSlowPathPayload(0, frame.Span, wire);
            packet = wire.AsMemory(0, size);
            if (!receiver.TryReadSlowPath(ref packet, false, out _) || !packet.Span.SequenceEqual(frame.Span))
                throw new InvalidOperationException();
            return packet.Length;
        }

        for (int i = 0; i < 3000; i++) _ = Read();
        long start = GC.GetAllocatedBytesForCurrentThread();
        int count = 0;
        for (int i = 0; i < 16384; i++) count += Read();
        long allocated = GC.GetAllocatedBytesForCurrentThread() - start;
        Assert.AreEqual(16384 * 3, count);
        Assert.AreEqual(0L, allocated);
    }
}

using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using HvRDP.Channels;
using HvRDP.Memory;
using HvRDP.Protocol;
using HvRDP.Security;
using HvRDP.Transport;
using static HvRDP.Tests.TransportSecurity.OfflineIo;

namespace HvRDP.Tests.TransportSecurity;

[TestClass]
public sealed class WriterTests
{
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_writeLock")]
    private static extern ref SemaphoreSlim Gate(ConnectionWriter writer);

    // Hold the first buffer by reference until the reader consumes it. A copy made
    // at WriteAsync entry alone would hide reuse of the shared encoder buffer.
    private sealed class SlowSink : MemoryStream
    {
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal ConcurrentQueue<byte[]> Packets { get; } = new();
        internal bool Changed;
        internal int Flushes;
        private int _busy;

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Assert.AreEqual(0, Interlocked.Exchange(ref _busy, 1), "Overlapping writes or missing flush.");
            byte[] snapshot = buffer.ToArray();
            Entered.TrySetResult();
            await Resume.Task.WaitAsync(cancellationToken).WaitAsync(TimeSpan.FromSeconds(5));
            await Task.Delay(1, cancellationToken).WaitAsync(TimeSpan.FromSeconds(5));
            Changed |= !buffer.Span.SequenceEqual(snapshot);
            Packets.Enqueue(buffer.ToArray());
        }

        public override Task FlushAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Flushes);
            Assert.AreEqual(1, Interlocked.Exchange(ref _busy, 0));
            return Task.CompletedTask;
        }
    }

    private static OutboundCommand Key(int worker, int round) => new()
    {
        Kind = OutboundCommandKind.UnicodeKey,
        Down = true,
        Code = (ushort)((worker << 8) | round)
    };

    private static byte[] ChannelData(int worker)
    {
        byte[] payload = new byte[2 * StaticChannelMux.ChannelChunkLength + 1 + worker];
        for (int i = 0; i < payload.Length; i++) payload[i] = (byte)(worker * 31 + i);
        return payload;
    }

    // Each even producer owns a distinct channel and its own fragmentation cursor.
    private static Task Send(ConnectionWriter writer, int worker, int round, StandardRdpSecurity? security,
        CancellationToken token)
    {
        if ((worker & 1) != 0)
            return writer.WriteFastPathInputAsync(Key(worker, round), security, null, token).AsTask();
        byte[] chunk = StaticChannelMux.MakeChunk(ChannelData(worker),
            round * StaticChannelMux.ChannelChunkLength, showProtocol: true);
        return writer.WriteMcsSendDataAsync(1007, (ushort)(1100 + worker), 0, chunk, security, token).AsTask();
    }

    private static Task[] StartEight(Func<int, Task> work) =>
        Enumerable.Range(0, 8).Select(worker => Task.Factory.StartNew(() => work(worker),
            CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap()).ToArray();

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public async Task EightProducersPreserveChannelFragmentsAndWireOrder(bool encrypted, bool salted)
    {
        using var sink = new SlowSink();
        using var writer = new ConnectionWriter(() => sink);
        var security = encrypted ? PacketSecurityTests.Layer(false, salted) : null;
        var receiver = encrypted ? PacketSecurityTests.Layer(true, salted) : null;
        using var started = new CountdownEvent(8);
        using var stop = new CancellationTokenSource();
        var threads = new ConcurrentDictionary<int, byte>();
        var tasks = StartEight(async worker =>
        {
            threads.TryAdd(Environment.CurrentManagedThreadId, 0);
            for (int round = 0; round < 3; round++)
            {
                var sending = Send(writer, worker, round, security, stop.Token);
                if (round == 0) started.Signal();
                await sending.WaitAsync(TimeSpan.FromSeconds(5));
            }
        });
        try
        {
            await sink.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.IsTrue(started.Wait(TimeSpan.FromSeconds(5)));
            Assert.AreEqual(8, threads.Count);
            Assert.AreEqual(0, Gate(writer).CurrentCount);
            sink.Resume.SetResult();
            await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.IsFalse(sink.Changed);
            Assert.AreEqual(1, Gate(writer).CurrentCount);
            Assert.AreEqual(24, sink.Flushes);
            Assert.AreEqual(24, sink.Packets.Count);
            int[] cursor = new int[8];
            foreach (byte[] packet in sink.Packets) CheckPacket(packet, receiver, cursor);
            CollectionAssert.AreEqual(Enumerable.Repeat(3, 8).ToArray(), cursor);
        }
        finally
        {
            sink.Resume.TrySetResult();
            stop.Cancel();
        }
    }

    private static void CheckPacket(byte[] packet, StandardRdpSecurity? receiver, int[] cursor)
    {
        Assert.IsTrue(TpktFastPathFramer.TryInspectFrame(packet, out var hdr, out _, out _));
        Assert.AreEqual(packet.Length, hdr.TotalLength);
        if (hdr.Kind == FramedPduKind.FastPath)
        {
            ReadOnlyMemory<byte> body = packet.AsMemory(hdr.HeaderLength);
            if (receiver != null) Assert.IsTrue(receiver.TryReadFastPath((byte)(packet[0] >> 6), ref body));
            Assert.AreEqual(3, body.Length);
            int worker = body.Span[2];
            Assert.IsTrue(worker is 1 or 3 or 5 or 7);
            Assert.AreEqual((byte)0x80, body.Span[0]);
            Assert.AreEqual(cursor[worker]++, (int)body.Span[1]);
            return;
        }

        Assert.AreEqual("02F080640006", Convert.ToHexString(packet.AsSpan(4, 6)));
        int owner = BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(10)) - 1100;
        Assert.IsTrue(owner is 0 or 2 or 4 or 6);
        int round = cursor[owner]++;
        int header = packet[13] < 128 ? 14 : 15;
        int length = header == 14 ? packet[13] : BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(13)) & 0x7FFF;
        Assert.AreEqual(packet.Length - header, length);
        ReadOnlyMemory<byte> chunk = packet.AsMemory(header);
        if (receiver != null) Assert.IsTrue(receiver.TryReadSlowPath(ref chunk, true, out _));
        byte[] expected = ChannelData(owner);
        Assert.AreEqual(expected.Length, BinaryPrimitives.ReadInt32LittleEndian(chunk.Span));
        uint flags = StaticChannelMux.ChannelFlagShowProtocol |
            (round == 0 ? StaticChannelMux.ChannelFlagFirst : round == 2 ? StaticChannelMux.ChannelFlagLast : 0u);
        Assert.AreEqual(flags, BinaryPrimitives.ReadUInt32LittleEndian(chunk.Span[4..]));
        int offset = round * StaticChannelMux.ChannelChunkLength;
        Assert.IsTrue(chunk.Span[8..].SequenceEqual(expected.AsSpan(offset,
            Math.Min(StaticChannelMux.ChannelChunkLength, expected.Length - offset))));
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(1)]
    public async Task CancellingQueuedMcsOrFastWriteDoesNotStealThePermit(int worker)
    {
        using var sink = new SlowSink();
        using var writer = new ConnectionWriter(() => sink);
        using var stop = new CancellationTokenSource();
        Task first = writer.WriteAsync(new byte[] { 7 }, default).AsTask();
        await sink.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var queued = Send(writer, worker, 0, null, stop.Token);
        stop.Cancel();
        try
        {
            var ex = await Fails<OperationCanceledException>(queued).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.AreEqual(stop.Token, ex.CancellationToken);
            Assert.AreEqual(0, Gate(writer).CurrentCount);
        }
        finally
        {
            sink.Resume.TrySetResult();
            await first.WaitAsync(TimeSpan.FromSeconds(5));
        }
        await Send(writer, worker, 1, null, default).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(2, sink.Packets.Count);
        Assert.AreEqual(1, Gate(writer).CurrentCount);
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(1)]
    public async Task DisposalMustNotClearMemoryStillOwnedByPendingWrite(int worker)
    {
        using var sink = new SlowSink();
        var transport = new VmConnectTransport(Stream.Null, sink);
        var gateHandle = Gate(transport.Writer).AvailableWaitHandle.SafeWaitHandle;
        var pending = Send(transport.Writer, worker, 0, null, default);
        await sink.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Task closing = Close(transport);
        sink.Resume.TrySetResult();
        try { await pending.WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (ObjectDisposedException) when (gateHandle.IsClosed) { }
        finally { await closing.WaitAsync(TimeSpan.FromSeconds(5)); }
        Assert.IsTrue(gateHandle.IsClosed);
        Assert.IsFalse(sink.Changed, "The writer changed bytes before the stream released its memory.");
    }

    [TestMethod]
    public async Task AbortAndDisposeMustReleaseAllEightPendingWrites()
    {
        using var sink = new SlowSink();
        var transport = new VmConnectTransport(Stream.Null, sink);
        var handle = Gate(transport.Writer).AvailableWaitHandle.SafeWaitHandle;
        using var started = new CountdownEvent(8);
        using var stop = new CancellationTokenSource();
        var writes = new Task[8];
        Task[] tasks = StartEight(async worker =>
        {
            var write = writes[worker] = Send(transport.Writer, worker, 0, null, stop.Token);
            started.Signal();
            try { await write.WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (ObjectDisposedException) when (handle.IsClosed) { }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        });
        try
        {
            await sink.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.IsTrue(started.Wait(TimeSpan.FromSeconds(5)));
            Task abort = Task.Run(transport.Abort);
            Task closing = Close(transport);
            Task duplicate = Task.Run(() => Close(transport));
            // A draining implementation may await the in-flight write. Let the
            // reader finish as soon as disposal starts, before joining teardown.
            sink.Resume.TrySetResult();
            await Task.WhenAll(abort, closing, duplicate).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.IsTrue(handle.IsClosed);
            try { await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (TimeoutException error)
            {
                int pending = writes.Count(task => !task.IsCompleted);
                throw new TimeoutException($"{pending}/8 writes still pending after disposal and reader release.", error);
            }
            Assert.IsTrue(tasks.All(task => task.IsCompletedSuccessfully));
        }
        finally
        {
            stop.Cancel();
            sink.Resume.TrySetResult();
            await Close(transport);
        }
    }

    [TestMethod]
    [DataRow(0, false)]
    [DataRow(127, false)]
    [DataRow(128, false)]
    [DataRow(123, true)]
    [DataRow(124, true)]
    [DataRow(16379, true)]
    [DataRow(16383, false)]
    public async Task McsLengthIncludesOptionalHeaderAndNeverLeaksPreviousPacket(int size, bool withFlags)
    {
        using var wire = new MemoryStream();
        using var writer = new ConnectionWriter(() => wire);
        await writer.WriteMcsSendDataAsync(1001, 1003, 0, new byte[16383], null, default).AsTask()
            .WaitAsync(TimeSpan.FromSeconds(5));
        wire.SetLength(0);
        byte[] data = new byte[size];
        Array.Fill(data, (byte)0xDE);
        ushort flags = withFlags ? SecurityHeader.SecHeartbeat : (ushort)0;
        await writer.WriteMcsSendDataAsync(1001, 1003, flags, data, null, default).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        byte[] packet = wire.ToArray();
        int length = size + (withFlags ? 4 : 0);
        int header = length > 127 ? 15 : 14;
        Assert.AreEqual(header + length, packet.Length);
        Assert.AreEqual(packet.Length, (int)BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(2)));
        string encoded = length > 127 ? $"{length | 0x8000:X4}" : $"{length:X2}";
        Assert.AreEqual(encoded, Convert.ToHexString(packet.AsSpan(13, header - 13)));
        if (withFlags) Assert.AreEqual((uint)flags, BinaryPrimitives.ReadUInt32LittleEndian(packet.AsSpan(header)));
        Assert.IsTrue(packet.AsSpan(packet.Length - size).SequenceEqual(data));
    }

    [TestMethod]
    [DataRow(1000, 1)]
    [DataRow(1001, 16384)]
    public async Task EncoderFailureReleasesGateAndWritesNothing(int user, int length)
    {
        using var wire = new MemoryStream();
        using var writer = new ConnectionWriter(() => wire);
        await Fails<ArgumentOutOfRangeException>(writer.WriteMcsSendDataAsync((ushort)user, 1003, 0,
            new byte[length], null, default).AsTask()).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(0L, wire.Length);
        await writer.WriteFastPathInputAsync(Key(1, 2), null, null, default).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual("0405800201", Convert.ToHexString(wire.ToArray()));
    }
}

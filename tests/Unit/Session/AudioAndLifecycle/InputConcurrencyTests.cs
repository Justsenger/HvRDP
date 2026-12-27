using System.Collections.Concurrent;
using HvRDP.Channels;
using static HvRDP.Tests.AudioAndLifecycle.AudioFixture;

namespace HvRDP.Tests.AudioAndLifecycle;

internal static class ConcurrentRun
{
    // Eight dedicated producer threads plus one peer. A failed participant releases all other waiters.
    internal static async Task Run(Action<int, Action> producer, Action<Action> peer)
    {
        using var stop = new CancellationTokenSource();
        using var barrier = new Barrier(9);
        void Meet()
        {
            if (!barrier.SignalAndWait(TimeSpan.FromSeconds(8), stop.Token))
                throw new TimeoutException("Producer rendezvous timed out");
        }
        Task Participant(Action work) => Worker(() =>
        {
            try { work(); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            catch
            {
                stop.Cancel();
                throw;
            }
        });
        var workers = Enumerable.Range(0, 8).Select(id => Participant(() => producer(id, Meet))).ToList();
        workers.Add(Participant(() => peer(Meet)));
        await Task.WhenAll(workers).WaitAsync(TimeSpan.FromSeconds(8));
    }

    internal static void Until(Func<bool> condition, string detail)
    {
        Assert.IsTrue(SpinWait.SpinUntil(condition, TimeSpan.FromSeconds(8)), detail);
    }
}

[TestClass]
[DoNotParallelize]
public sealed class InputConcurrencyTests
{
    private sealed class PauseDrain : IHvRdpPacketTap
    {
        internal Action? Incoming;
        internal int Closing;

        public void OnFrameCommitted(long sequence, int width, int height, ReadOnlySpan<byte> pixels) { }

        public void OnPacket(HvRdpPacketDirection direction, HvRdpPacketLayer layer, string name, ReadOnlySpan<byte> pdu)
        {
            if (direction == HvRdpPacketDirection.Outbound && layer == HvRdpPacketLayer.DynamicChannel &&
                name == AudinChannel.DvcChannelName && pdu is [AudinChannel.MsgSndinDataIncoming])
                Interlocked.Exchange(ref Incoming, null)?.Invoke();
            if (direction == HvRdpPacketDirection.Inbound && layer == HvRdpPacketLayer.McsChannel &&
                name == "drdynvc" && pdu is [0x40, 3])
                Volatile.Write(ref Closing, 1);
        }
    }

    [TestMethod]
    [DataRow(64, 8)]
    [DataRow(4, 262144)]
    public async Task EightSendersFillQueueWhileCloseAndReopenArePending(int capacity, int size)
    {
        var tap = new PauseDrain();
        await using var run = new OfflineSession(OfflineSession.Options with { PacketTap = tap });
        var input = run.Session.AudioInput!;
        run.Start();
        run.Peer.OpenInput();
        ConcurrentRun.Until(() => input.ActiveFormat == Mono, "Input not ready");
        int rejected = 0;
        Task? cleanup = null;

        void Producer(int id, Action meet)
        {
            if (id == 0)
            {
                // Keep the first drain in flight until the other seven producers and the close reach it.
                tap.Incoming = () =>
                {
                    var block = new byte[size];
                    for (int i = 1; i <= capacity + 1; i++)
                    {
                        block[0] = (byte)i;
                        if (!input.SendAudio(Mono, block)) rejected++;
                    }
                    meet();
                    ConcurrentRun.Until(() => Volatile.Read(ref tap.Closing) != 0, "No close received");
                };
                Assert.IsTrue(input.SendAudio(Mono, [0, 0]));
            }
            else
            {
                meet();
                Assert.IsFalse(input.SendAudio(Mono, [1]));
                input.SendAudio(Mono, [(byte)id, 0]);
            }
            meet();
            Assert.IsFalse(input.SendAudio(Mono, new byte[8]));
            Assert.IsFalse(input.SendAudio(Stereo, new byte[7]));
            Assert.IsTrue(input.SendAudio(Stereo, [(byte)id, 0, 0, 0, 0, 0, 0, 0]));
            meet();
            input.SendAudio(Stereo, new byte[8]);
        }

        await ConcurrentRun.Run(Producer, meet =>
        {
            meet();
            run.Peer.CloseInput(3);
            run.Peer.OpenInput(4, 1);
            ConcurrentRun.Until(() => input.ActiveFormat == Stereo, "No replacement input");
            meet();
            meet();
            cleanup = run.Session.DisposeAsync().AsTask();
        }).WaitAsync(TimeSpan.FromSeconds(8));
        Assert.IsNotNull(cleanup);
        await cleanup.WaitAsync(TimeSpan.FromSeconds(8));
        var end = await run.Done.Task.WaitAsync(TimeSpan.FromSeconds(8));
        Assert.AreEqual(HvRdpErrorCode.Cancelled, end.ErrorCode, end.Message);
        Assert.IsFalse(input.IsAvailable);
        Assert.AreEqual(0, rejected, "While full, the queue must evict old audio and accept the newest block.");
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(1)]
    public async Task EightSendersRaceCloseReplacementAndSessionDisposal(int first)
    {
        const int generations = 8;
        await using var run = new OfflineSession();
        var input = run.Session.AudioInput!;
        var edges = new ConcurrentQueue<bool>();
        input.AvailabilityChanged += edges.Enqueue;
        run.Start();
        await run.Connected.Task.WaitAsync(TimeSpan.FromSeconds(8));
        Task? cleanup = null;
        int accepted = 0;
        static byte Id(int generation) => (byte)(generation + 3);
        HvRdpAudioFormat Active(int generation) => (generation + first) % 2 == 0 ? Mono : Stereo;

        void Produce(int id, Action meet)
        {
            for (int g = 0; g < generations; g++)
            {
                var active = Active(g);
                byte[] samples = [(byte)g, (byte)id, 0, 0, 0, 0, 0, 0];
                meet();
                Assert.IsFalse(input.SendAudio(Active(g + 1), samples));
                Assert.IsFalse(input.SendAudio(active, samples.AsSpan(0, 7)));
                Assert.IsTrue(input.SendAudio(active, samples));
                Interlocked.Increment(ref accepted);
                meet();
                // Race the close itself, with both valid and deliberately incomplete frames.
                for (byte n = 1; n <= 4; n++)
                {
                    samples[2] = n;
                    if (input.SendAudio(active, samples)) Interlocked.Increment(ref accepted);
                    Assert.IsFalse(input.SendAudio(active, samples.AsSpan(0, 1)));
                    Thread.Yield();
                }
                meet();
            }
        }

        void Control(Action meet)
        {
            for (int g = 0; g < generations; g++)
            {
                if (g == 0) run.Peer.OpenInput(Id(g), (uint)first);
                ConcurrentRun.Until(() => input.ActiveFormat == Active(g), $"Opening generation {g}");
                meet();
                byte expectedGen = (byte)g;
                ConcurrentRun.Until(
                    () => run.Writes.DynamicData.Count(p => p.Length == 11 && p[2] == AudinChannel.MsgSndinData && p[3] == expectedGen && p[5] == 0) == 8,
                    $"Flushing stable blocks for generation {g}");
                meet();
                if (g < generations - 1)
                {
                    run.Peer.CloseInput(Id(g));
                    ConcurrentRun.Until(() => !input.IsAvailable, $"Closing generation {g}");
                    // Rebind while the producers may still be finishing sends in the old format.
                    run.Peer.OpenInput(Id(g + 1), (uint)((g + 1 + first) % 2));
                    ConcurrentRun.Until(() => input.ActiveFormat == Active(g + 1), $"Replacing generation {g}");
                }
                else cleanup = run.Session.DisposeAsync().AsTask();
                meet();
            }
        }

        await ConcurrentRun.Run(Produce, Control).WaitAsync(TimeSpan.FromSeconds(8));
        Assert.IsNotNull(cleanup);
        await cleanup.WaitAsync(TimeSpan.FromSeconds(8));
        Assert.IsFalse(input.IsAvailable);
        Assert.IsNull(input.ActiveFormat);
        Assert.IsFalse(input.SendAudio(Mono, [0, 1]));
        Assert.AreEqual(HvRdpErrorCode.Cancelled, (await run.Done.Task.WaitAsync(TimeSpan.FromSeconds(8))).ErrorCode);
        Assert.IsTrue(accepted >= 8 * generations);
        Assert.IsTrue(edges.First());
        Assert.IsFalse(edges.Last());
        var closed = new HashSet<byte>();
        var received = new HashSet<(byte Generation, byte Producer, byte Ordinal)>();
        foreach (byte[] pdu in run.Writes.DynamicData)
        {
            if (pdu[0] == 0x40)
            {
                closed.Add(pdu[1]);
                continue;
            }
            if (pdu[2] != AudinChannel.MsgSndinData) continue;
            Assert.IsFalse(closed.Contains(pdu[1]), "Sample passed the close acknowledgement");
            Assert.AreEqual(11, pdu.Length);
            Assert.AreEqual(Id(pdu[3]), pdu[1]);
            Assert.IsTrue(pdu[4] < 8 && pdu[5] <= 4);
            Assert.IsTrue(received.Add((pdu[3], pdu[4], pdu[5])), "Duplicate microphone block");
        }
        Assert.HasCount(generations - 1, closed);
        for (byte g = 0; g < generations - 1; ++g)
            for (byte producer = 0; producer < 8; producer++)
                Assert.IsTrue(received.Contains((g, producer, 0)), $"Missing stable block {g}/{producer}");
    }

    [TestMethod]
    [DataRow(false, 2)]
    [DataRow(true, 2)]
    [DataRow(false, 1596)]
    [DataRow(false, 1598)]
    [DataRow(true, 4096)]
    public async Task BackloggedAudioCannotStartWritingAfterInputClosed(bool replace, int length)
    {
        await using var run = new OfflineSession();
        var input = run.Session.AudioInput!;
        var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fresh = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        input.AvailabilityChanged += ready => { if (!ready) closed.TrySetResult(); };
        static bool OldBlock(byte[] p) =>
            p is [0x30, 3, 6, 7, 8, ..] or [0x24, 3, _, _, 6, 7, 8, ..];
        run.Writes.OnDynamic = pdu =>
        {
            if (pdu is [0x30, 3, AudinChannel.MsgSndinOpenReply, ..])
            {
                paused.TrySetResult();
                return release.Task;
            }
            if (pdu is [0x30, 4, AudinChannel.MsgSndinData, ..]) fresh.TrySetResult();
            return Task.CompletedTask;
        };
        run.Start();
        run.Peer.OpenInput();
        try
        {
            await paused.Task.WaitAsync(TimeSpan.FromSeconds(8));
            Assert.IsTrue(input.SendAudio(Mono, [7, 8, .. new byte[length - 2]]));
            Assert.IsFalse(run.Writes.DynamicData.Any(OldBlock));
            if (!replace) run.Peer.CloseInput(3);
            run.Peer.OpenInput(4, 1);
            await closed.Task.WaitAsync(TimeSpan.FromSeconds(8));
            ConcurrentRun.Until(() => input.ActiveFormat == Stereo, "New input did not open");
            Assert.IsTrue(input.SendAudio(Stereo, new byte[8]));
        }
        finally { release.TrySetResult(); }
        await fresh.Task.WaitAsync(TimeSpan.FromSeconds(8));
        Assert.IsFalse(run.Writes.DynamicData.Any(OldBlock),
            "A stale microphone payload reached the writer after the old endpoint closed.");
    }

    [TestMethod]
    [DataRow(0u)]
    [DataRow(1u)]
    public async Task EightProducersKeepFragmentedBlocksContiguous(uint index)
    {
        var wire = new ConcurrentQueue<byte[]>();
        var mux = new StaticChannelMux((_, packet) => wire.Enqueue(packet[8..]));
        var dynamic = new DrdynvcMux(mux);
        var input = new AudinChannel(() => { });
        dynamic.RegisterListener(input);
        mux.Register(dynamic);
        mux.BindServerChannelIds([1004]);
        dynamic.OnDataReceived([0x10, 3, .. "AUDIO_INPUT"u8, 0]);
        dynamic.OnDataReceived([0x30, 3, .. CaptureOffer(Format(), Float())]);
        dynamic.OnDataReceived([0x30, 3, .. Open(index)]);
        wire.Clear();
        await ConcurrentRun.Run((id, meet) =>
        {
            meet();
            for (int i = 1; i <= 8; i++)
            {
                byte[] data = [.. Enumerable.Repeat((byte)(id * 8 + i), 4096)];
                Assert.IsTrue(input.SendAudio(index == 0 ? Mono : Stereo, data));
                Array.Clear(data);
            }
        }, meet => meet()).WaitAsync(TimeSpan.FromSeconds(8));
        dynamic.OnDataReceived([0x40, 3]);
        var packets = wire.ToArray();
        Assert.HasCount(64 * 4 + 1, packets);
        var seen = new HashSet<byte>();
        for (int i = 0; i < 256; i += 4)
        {
            CollectionAssert.AreEqual(new byte[] { 0x30, 3, 5 }, packets[i]);
            Assert.IsTrue(packets[i + 1] is [0x24, 3, 1, 16, 6, ..]);
            Assert.IsTrue(packets[i + 2] is [0x30, 3, ..]);
            Assert.IsTrue(packets[i + 3] is [0x30, 3, ..]);
            byte[] data = [.. packets[i + 1][5..], .. packets[i + 2][2..], .. packets[i + 3][2..]];
            Assert.HasCount(4096, data);
            Assert.IsTrue(data.All(sample => sample == data[0]));
            Assert.IsTrue(data[0] is >= 1 and <= 64 && seen.Add(data[0]));
        }
        CollectionAssert.AreEqual(new byte[] { 0x40, 3 }, packets[^1]);
    }
}

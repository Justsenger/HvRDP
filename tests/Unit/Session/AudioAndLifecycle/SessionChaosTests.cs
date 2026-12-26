using System.Collections.Concurrent;
using HvRDP.Memory;
using static HvRDP.Tests.AudioAndLifecycle.AudioFixture;
using static HvRDP.Tests.AudioAndLifecycle.ConcurrentRun;

namespace HvRDP.Tests.AudioAndLifecycle;

[TestClass]
[DoNotParallelize]
public sealed class SessionChaosTests
{
    private static (long Leases, long Slots, long Bytes) Resources() =>
        (Interlocked.Read(ref FrameLeasePool.ActiveLeases), FrameLeasePool.ActiveUnmanagedAllocations,
            FrameLeasePool.TotalAllocatedUnmanagedBytes);

    private static Task FinalizePending() => Worker(() =>
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    });

    [TestMethod]
    [DataRow(8)]
    [DataRow(191)]
    [DataRow(1031)]
    [DataRow(65537)]
    [DataRow(20261226)]
    public async Task EightHostThreadsSurviveTwoQualityReconnectsAndRacingDisposal(int seed)
    {
        await FinalizePending().WaitAsync(TimeSpan.FromSeconds(8));
        var baseline = Resources();
        Assert.AreEqual(0L, baseline.Leases, "Live frame lease before stress test");
        var faults = new ConcurrentQueue<Exception>();
        void OnFault(object? sender, UnobservedTaskExceptionEventArgs e)
        {
            faults.Enqueue(e.Exception.Flatten());
            e.SetObserved();
        }

        TaskScheduler.UnobservedTaskException += OnFault;
        try
        {
            await Exercise(seed).WaitAsync(TimeSpan.FromSeconds(8));
            await FinalizePending().WaitAsync(TimeSpan.FromSeconds(8));
            Assert.IsEmpty(faults, string.Join(Environment.NewLine, faults));
            Assert.AreEqual(baseline, Resources(), $"Frame leases or allocations survived seed {seed}");
        }
        finally { TaskScheduler.UnobservedTaskException -= OnFault; }
    }

    private static async Task Exercise(int seed)
    {
        using var second = new OfflinePeer();
        using var third = new OfflinePeer();
        using var secondWire = new WireSink();
        using var thirdWire = new WireSink();
        await using var lab = new OfflineSession();
        var session = lab.Session;
        var input = session.Input;
        var output = session.AudioOutput!;
        var recording = session.AudioInput!;
        var clipboard = session.Clipboard!;
        OfflinePeer[] peers = [lab.Peer, second, third];
        WireSink[] wires = [lab.Writes, secondWire, thirdWire];
        HvRdpQualityMode[] modes = [HvRdpQualityMode.Balanced, HvRdpQualityMode.Quality, HvRdpQualityMode.FrameRate];
        var hostStops = new ConcurrentBag<Task>();
        var colors = new ConcurrentQueue<byte>();
        var sounds = new ConcurrentQueue<byte>();
        var snapshots = new ConcurrentQueue<string?>();
        var errors = new ConcurrentQueue<Exception>();
        int logins = 0, caps = 0, resets = 0, readbacks = 0;
        session.LoginCompleted += () => Interlocked.Increment(ref logins);
        session.GfxCapsConfirmed += _ => Interlocked.Increment(ref caps);
        clipboard.RemoteClipboardReset += _ => Interlocked.Increment(ref resets);
        clipboard.ClipboardReceived += item => snapshots.Enqueue(item.Text);
        output.AudioReceived += packet => sounds.Enqueue(packet.PcmBytes[0]);
        session.FrameReceived += frame =>
        {
            try
            {
                using var held = frame.Retain();
                CheckFrame(held);
                colors.Enqueue(held.Pixels[0]);
            }
            catch (Exception error) { errors.Enqueue(error); }
        };
        lab.Start(attempt => (peers[attempt - 1], wires[attempt - 1]));

        void Operate(int role, int generation, Random random, bool stable)
        {
            int n = random.Next(1, 200);
            switch (role)
            {
                case 0:
                    if (stable) Assert.IsTrue(session.SetQualityMode(modes[generation]));
                    break;
                case 1:
                    bool resized = input.RequestResize(640 + 2 * n, 480 + n, (uint)(100 + n));
                    if (stable) Assert.IsTrue(resized);
                    break;
                case 2:
                    bool keys = input.SendScanCodes([new(30, false, true), new(30, false, false)]);
                    if (stable) Assert.IsTrue(keys);
                    break;
                case 3:
                    bool mouse = input.SendPointer((ushort)n, (ushort)(n + 1));
                    if (stable) Assert.IsTrue(mouse);
                    break;
                case 4:
                    bool published = clipboard.SetClipboard(new($"host {generation}/{n}"));
                    if (stable) Assert.IsTrue(published);
                    break;
                case 5:
                    bool sent = recording.SendAudio(generation == 1 ? Stereo : Mono,
                        [(byte)generation, (byte)n, 0, 0, 0, 0, 0, 0]);
                    if (stable) Assert.IsTrue(sent);
                    break;
                case 6:
                    using (session.SubscribeGpuFrames(() => errors.Enqueue(new InvalidOperationException("Software GPU callback")),
                        out var reader))
                    {
                        using var gpu = reader.TakeLatest();
                        Assert.IsNull(gpu);
                        Assert.AreEqual(0UL, reader.RequestCpu());
                    }
                    break;
                case 7:
                    using (var captured = session.CaptureFrame())
                    {
                        if (stable) Assert.IsNotNull(captured);
                        if (captured is null) break;
                        byte original = captured.Pixels[0];
                        using var retained = captured.Retain();
                        Thread.Yield();
                        CheckFrame(retained);
                        Assert.AreEqual(original, retained.Pixels[0]);
                        Interlocked.Increment(ref readbacks);
                    }
                    break;
            }
        }

        void Host(int role, Action meet)
        {
            var random = new Random(seed ^ (role * 7919));
            for (int g = 0; g < peers.Length; g++)
            {
                meet();
                for (int i = 0; i < 16; i++)
                {
                    Operate(role, g, random, true);
                    Thread.SpinWait(random.Next(64, 1000));
                }
                meet();
                meet();
                // One quality transition per active connection. The other workers keep using the public endpoints.
                if (role == 0 && g < 2) Assert.IsTrue(session.SetQualityMode(modes[g + 1]));
                else if (g == 2 && role is 0 or 3) hostStops.Add(session.DisposeAsync().AsTask());
                else
                {
                    for (int i = 0; i < 12; i++)
                    {
                        Operate(role, g, random, false);
                        Thread.Yield();
                    }
                }
                meet();
            }
        }

        void Server(Action meet)
        {
            for (int g = 0; g < peers.Length; g++)
            {
                int attempt = g + 1;
                var peer = peers[g];
                var wire = wires[g];
                byte marker = (byte)(attempt * 50);
                string greeting = $"peer {g}";
                Until(() => Volatile.Read(ref lab.Opens) == attempt, $"No connection {attempt}");
                if (g > 0)
                {
                    using var previous = session.CaptureFrame();
                    Assert.IsNotNull(previous);
                    CheckFrame(previous);
                    peer.Activate();
                }
                peer.Login();
                peer.OpenDisplay();
                peer.OpenGraphics();
                peer.OpenClipboard();
                peer.Text(greeting);
                peer.OpenInput(index: g == 1 ? 1u : 0u);
                peer.OpenOutput();
                peer.Audio(marker);
                peer.Frame(marker);
                Until(() => colors.Contains(marker) && sounds.Contains(marker) && snapshots.Contains(greeting)
                    && recording.IsAvailable && Volatile.Read(ref logins) == attempt && Volatile.Read(ref caps) == attempt,
                    $"Incomplete activation {attempt}");
                Assert.AreEqual(modes[g], session.Runtime.Run.Quality);
                Assert.AreEqual(g == 1 ? Stereo : Mono, recording.ActiveFormat);
                meet();
                for (byte j = 1; j <= 16; j++)
                {
                    byte value = (byte)(marker + j);
                    peer.Frame(value);
                    peer.Audio(value);
                    if ((j & 3) == 0) peer.Text($"peer {g}/{j}");
                }
                meet();
                Until(() => colors.Contains((byte)(marker + 16)) && sounds.Contains((byte)(marker + 16))
                    && wire.Inputs > 0 && wire.WaveConfirms == 17 && wire.ClipLists > 0
                    && wire.DynamicData.Count(p => p is [0x30, 3, 6, ..]) == 16,
                    $"Missing traffic before transition {attempt}");
                meet();
                for (byte j = 17; j <= 22; j++)
                {
                    peer.Frame((byte)(marker + j));
                    peer.Audio((byte)(marker + j));
                    peer.Text($"last {g}/{j}");
                }
                meet();
            }
        }

        await Run(Host, Server).WaitAsync(TimeSpan.FromSeconds(8));
        Assert.HasCount(2, hostStops);
        await Task.WhenAll(hostStops).WaitAsync(TimeSpan.FromSeconds(8));
        var end = await lab.Done.Task.WaitAsync(TimeSpan.FromSeconds(8));
        Assert.AreEqual(HvRdpErrorCode.Cancelled, end.ErrorCode, end.Message);
        Assert.IsTrue(end.CancelledByCaller);
        Assert.AreEqual(1, lab.Connects);
        Assert.AreEqual(3, lab.Opens);
        Assert.AreEqual(1, lab.Disconnects);
        Assert.IsTrue(resets >= 15);
        Assert.IsTrue(readbacks >= 48);
        Assert.IsEmpty(errors, string.Join(Environment.NewLine, errors));
        Assert.IsNull(session.CaptureFrame());
        Assert.IsNull(session.Runtime.Graphics.Current);
        Assert.IsFalse(recording.IsAvailable);
        Assert.IsFalse(output.IsAvailable);
        Assert.IsFalse(clipboard.IsAvailable);
        Assert.IsFalse(input.SendScanCode(30, false, true));
        Assert.IsFalse(input.RequestResize(640, 480));
        Assert.IsFalse(session.SetQualityMode(HvRdpQualityMode.Quality));
        for (int g = 0; g < wires.Length; g++)
        {
            var blocks = wires[g].DynamicData.Where(p => p is [0x30, 3, 6, ..]);
            Assert.IsTrue(blocks.All(p => p[3] == g), $"Wrong audio generation on connection {g}");
        }
    }

    private static void CheckFrame(HvRdpFrame frame)
    {
        Assert.AreEqual(320, frame.Width);
        Assert.AreEqual(240, frame.Height);
        Assert.AreEqual(320 * 240 * 4, frame.ByteLength);
        var pixels = frame.Pixels;
        Assert.AreEqual(pixels[0], pixels[^4]);
        Assert.AreEqual((byte)50, pixels[1]);
        Assert.AreEqual((byte)60, pixels[^2]);
        Assert.AreEqual((byte)255, pixels[^1]);
    }
}

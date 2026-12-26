using HvRDP.Channels;
using HvRDP.Graphics;
using HvRDP.Memory;
using HvRDP.Transport;

namespace HvRDP.Tests.DisplayAndInput;

[TestClass]
public sealed class RecoveryTests
{
    [TestMethod]
    [DataRow("before", 1920, 1080, 1920, 1080)]
    [DataRow("parsed", 5120, 1440, 2560, 720)]
    [DataRow("race", 1921, 1080, 1920, 1080)]
    [DataRow("race", 5120, 1440, 2560, 720)]
    [DataRow("race", 1440, 2560, 1440, 2560)]
    [DataRow("handshake", 7680, 2160, 2560, 720)]
    [DataRow("handshake", 3840, 2160, 2560, 1440)]
    public async Task ResizeStraddlesRealErrorAndQueueSwap(string stage, int w, int h, int x, int y)
    {
        using var first = new MemoryPeer();
        using var second = new MemoryPeer();
        var tap = new DisplayObserver();
        await using var runtime = new SessionRuntime(Offline.Options with
        {
            Width = 3840, Height = 2160, DesktopScale = 125, PacketTap = tap
        });
        var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var retry = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var exit = new TaskCompletionSource<HvRdpDisconnectInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        int attempts = 0, connections = 0;
        runtime.Connected += _ => { Interlocked.Increment(ref connections); connected.TrySetResult(); };
        runtime.Disconnected += info => exit.TrySetResult(info);
        runtime.StartCore(() =>
        {
            int attempt = Interlocked.Increment(ref attempts);
            if (attempt == 1) return (first.Pipe, Stream.Null);
            if (attempt != 2) throw new InvalidOperationException("Unexpected third handshake.");
            retry.TrySetResult();
            return (second.Pipe, Stream.Null);
        });

        void Resize() => Assert.IsTrue(runtime.Input.RequestResize(w, h, 225));
        first.Activate(1004, 3840, 2160);
        await connected.Task.WaitAsync(TimeSpan.FromSeconds(5));
        runtime.PresentDesktop(3840, 2160);
        var previous = runtime.Run;
        var token = previous.Lifetime.Token;
        Assert.IsTrue(runtime.Input.RequestResize(3840, 2160, 125));
        if (stage == "before") Resize();
        first.Error(0x112f);
        await tap.ErrorSeen.Task.WaitAsync(TimeSpan.FromSeconds(5));
        // Packet tap precedes parsing. Keep EOF gated until the router recorded the subcode.
        await Task.Run(() => Assert.IsTrue(SpinWait.SpinUntil(
            () => Volatile.Read(ref previous.LastError) == 0x112fu, TimeSpan.FromSeconds(3))))
            .WaitAsync(TimeSpan.FromSeconds(5));
        if (stage == "parsed") Resize();
        if (stage == "race")
        {
            var go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            async Task Compete(Action action) { await go.Task; action(); }
            var tasks = Task.WhenAll(Compete(first.Complete), Compete(Resize));
            go.SetResult();
            await tasks.WaitAsync(TimeSpan.FromSeconds(5));
        }
        else first.Complete();
        await retry.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsTrue(token.IsCancellationRequested);
        Assert.AreNotSame(previous, runtime.Run);
        Assert.IsFalse(previous.Outbound.TryEnqueueScanCode(30, false, true));
        Assert.IsFalse(runtime.Input.SendPause());
        if (stage == "handshake") Resize();
        var plan = runtime.Run.Options;
        var activation = new Layout(plan.Width, plan.Height, plan.DesktopScale);
        var fitted = new Layout(x, y, 225);
        var initial = new Layout(2560, 1440, 125);
        if (stage == "race") Assert.IsTrue(activation == initial || activation == fitted);
        else Assert.AreEqual(stage == "handshake" ? initial : fitted, activation);
        second.Activate(1009, (ushort)plan.Width, (ushort)plan.Height);
        second.OpenGraphics(1009);
        Assert.AreEqual(fitted, await tap.Sent.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.AreEqual(0u, runtime.Run.LastError);
        // A second oversized intent plus a second error must not start an endless handshake loop.
        Assert.IsTrue(runtime.Input.RequestResize(5120, 2880, 300));
        Assert.AreEqual(new Layout(2560, 1440, 300),
            await tap.Sent.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)));
        second.Error(0x112f);
        second.Complete();
        var result = await exit.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(0x112fu, result.NativeSubCode);
        Assert.AreEqual(HvRdpErrorCode.None, result.ErrorCode);
        Assert.AreEqual(2, attempts);
        Assert.AreEqual(1, connections);
        Assert.IsFalse(runtime.Input.RequestResize(1280, 720));
        Assert.IsFalse(tap.Sent.Reader.TryPeek(out _));
    }

    [TestMethod]
    [DataRow(0x1112fu, 3840, 2160)]
    [DataRow(0x112eu, 5120, 1440)]
    [DataRow(0x112fu, 2560, 1440)]
    [DataRow(0x112fu, 1920, 1920)]
    public async Task ExactSubcodeAndOversizeAreBothRequired(uint code, int w, int h)
    {
        using var peer = new MemoryPeer();
        await using var runtime = new SessionRuntime(Offline.Options with { Width = w, Height = h });
        var done = new TaskCompletionSource<HvRdpDisconnectInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        int attempts = 0;
        runtime.Disconnected += info => done.TrySetResult(info);
        runtime.StartCore(() =>
        {
            if (++attempts != 1) throw new InvalidOperationException("Unexpected retry.");
            return (peer.Pipe, Stream.Null);
        });
        peer.Activate(1004, (ushort)runtime.Run.Options.Width, (ushort)runtime.Run.Options.Height);
        peer.Error(code);
        peer.Complete();
        var result = await done.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(code, result.NativeSubCode);
        Assert.AreEqual(HvRdpErrorCode.None, result.ErrorCode);
        Assert.AreEqual(1, attempts);
    }

    [TestMethod]
    [DataRow("requested")]
    [DataRow("sent")]
    [DataRow("active")]
    [DataRow("activation")]
    public async Task EachOversizeSourceCanTriggerOneReduction(string source)
    {
        bool initial = source == "activation";
        var options = Offline.Options with { Width = initial ? 3840 : 1024, Height = initial ? 2160 : 768 };
        var state = new DesktopState(options);
        await using var run = new ConnectionRun(state.Initial, default);
        var p = new DisplayProbe();
        if (!initial) state.Present(source == "active" ? 3840 : 1280, source == "active" ? 2160 : 720);
        if (source == "sent") p.Display.RequestResize(3840, 2160, 125, 0);
        if (source == "requested") p.Display.QueueResize(5120, 1440, 175);
        if (source is "active" or "sent") p.Display.QueueResize(1600, 900, 150);
        lock (state.Gate)
        {
            var plan = state.Prepare(run, p.Display, ReconnectReason.DesktopBudgetFallback);
            Assert.IsNotNull(plan);
            var expected = source switch
            {
                "requested" => (2560, 720, 175u),
                "activation" => (2560, 1440, 100u),
                _ => (1600, 900, 150u)
            };
            Assert.AreEqual(expected, (plan.Width, plan.Height, plan.DesktopScale));
            Assert.AreEqual(0, state.Ready);
            Assert.IsTrue(state.BudgetLimited);
            Assert.IsFalse(p.Display.IsReady);
            Assert.IsNull(p.Display.GetDesktopState().LastSent);
            Assert.AreEqual(expected, p.Display.GetDesktopState().Target);
            state.Present(3840, 2160);
            Assert.IsNull(state.Prepare(run, p.Display, ReconnectReason.DesktopBudgetFallback));
            Assert.AreEqual(1, state.Ready);
        }
        await run.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task OlderRingEntryCannotOverrideNewerPublicResize(bool fallback)
    {
        await using var runtime = Offline.Connected();
        runtime.PresentDesktop(3840, 2160);
        var old = runtime.Run;
        old.GraphicsVersion = RdpgfxCapVersions.V100;
        // The current public sink bypasses the ring. Deliberately exercise the residual internal producer contract.
        Assert.IsTrue(old.Outbound.TryEnqueue(new()
        {
            Kind = OutboundItem.Operation.DisplayResize, Width = 1280, Height = 720, Scale = 100
        }));
        Assert.IsTrue(runtime.Input.RequestResize(5120, 1440, 225));
        Assert.AreEqual((5120, 1440, 225u), Offline.Display(runtime).GetDesktopState().Target);
        var reason = fallback ? ReconnectReason.DesktopBudgetFallback : ReconnectReason.QualityChanged;
        Assert.IsTrue(await runtime.PrepareNextAsync(reason).AsTask().WaitAsync(TimeSpan.FromSeconds(5)));
        var plan = runtime.Run.Options;
        Assert.AreEqual(fallback ? (2560, 720, 225u) : (4096, 1152, 225u),
            (plan.Width, plan.Height, plan.DesktopScale));
        Assert.AreEqual(0, old.Outbound.Count);
    }
}

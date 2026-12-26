using HvRDP.Channels;

namespace HvRDP.Tests.DisplayAndInput;

[TestClass]
public sealed class DisplayOrderTests
{
    private static readonly Layout s_initial = new(1280, 720, 100);
    private static readonly Layout s_direct = new(1600, 900, 125);
    private static readonly Layout s_queued = new(1920, 1080, 175);
    private static readonly byte[] s_caps = DisplayProbe.Caps();

    // Each event occurs once. Close must precede rebind. E can be a delayed rejection.
    // G either acknowledges the last emission, resets the surface or simulates a silent poll.
    [TestMethod]
    [DataRow(0x15, "match")]
    [DataRow(0x15, "reverse")]
    [DataRow(0x15, "silent")]
    [DataRow(0x57, "match")]
    [DataRow(0x57, "reverse")]
    [DataRow(0x57, "silent")]
    public void AllOrdersPreserveLatestUnrejectedIntent(int error, string graphics)
    {
        int checkedTraces = 0;
        var failures = new Dictionary<string, (int Count, string First)>();
        char[] order = "RQELFMGCB".ToCharArray();
        Visit(0);
        Assert.AreEqual(181440 * 6, checkedTraces);
        Assert.IsEmpty(failures, string.Join(" | ", failures.Select(pair =>
            $"{pair.Key} in {pair.Value.Count} traces, first {pair.Value.First}")));

        void Visit(int start)
        {
            if (start == order.Length)
            {
                foreach (int offset in (ReadOnlySpan<int>)[0, 199, 200, 599, 600, -1])
                {
                    checkedTraces++;
                    var trace = new Trace();
                    string? failure = trace.Run(order, (uint)error, graphics, offset);
                    if (failure is null) continue;
                    if (!failures.TryGetValue(failure, out var entry))
                        entry = (0, $"{new string(order)} at {offset} ms");
                    failures[failure] = (entry.Count + 1, entry.First);
                }
                return;
            }
            for (int i = start; i < order.Length; ++i)
            {
                if (order[i] == 'B' && order.AsSpan(start).Contains('C')) continue;
                (order[start], order[i]) = (order[i], order[start]);
                Visit(start + 1);
                (order[start], order[i]) = (order[i], order[start]);
            }
        }
    }

    private sealed class Trace
    {
        private Layout? _expected = s_initial;
        private Layout _last;
        private int _binding, _writes;
        private string? _failure;

        private void Capture(int id, ReadOnlySpan<byte> bytes)
        {
            _last = Layout.Decode(bytes);
            _writes++;
            if (id != _binding) _failure = "write on closed binding";
            if (_last != _expected) _failure = "stale or rejected layout emitted";
        }

        internal string? Run(char[] order, uint error, string graphics, int offset)
        {
            var d = new DispChannel(static () => { });
            _binding = 1;
            d.AcceptChannel(1, bytes => Capture(1, bytes));
            d.OnOpen();
            d.OnDataReceived(s_caps);
            d.OnGraphicsReset(1024, 768);
            d.RequestResize(1280, 720, 100, 1000);
            ulong tick = (ulong)(1000 + offset);
            foreach (char step in order)
            {
                switch (step)
                {
                    case 'R':
                        _expected = s_direct;
                        d.RequestResize(1601, 900, 125, tick);
                        break;
                    case 'Q':
                        _expected = s_queued;
                        d.QueueResize(1921, 1080, 175);
                        continue; // Leave one real dispatcher turn in which the old request can fail.
                    case 'E':
                        // A response to a previous send cannot be a rejection of unsent dimensions.
                        if (error == 0x57 && _last == _expected) _expected = null;
                        d.RejectResize(error);
                        break;
                    case 'L': d.OnLoginCompleted(); break;
                    case 'F': d.OnDesktopFrame(); break;
                    case 'M': d.OnInteractiveDesktopReady(); break;
                    case 'G':
                        if (graphics == "match") d.OnGraphicsReset(_last.Width, _last.Height);
                        if (graphics == "reverse") d.OnGraphicsReset(1024, 768);
                        break;
                    case 'C':
                        _binding = 0;
                        d.OnClose();
                        break;
                    case 'B':
                        _binding = 2;
                        d.AcceptChannel(2, bytes => Capture(2, bytes));
                        d.OnOpen();
                        int before = _writes;
                        d.OnDataReceived(s_caps);
                        if (_writes != before) tick = (ulong)((long)DisplayProbe.LastTick(d) + offset);
                        break;
                }
                d.GetWaitTimeoutMs(tick);
            }
            d.DrainPendingEventsOutsideLocks();
            for (int i = 0; i < 4; ++i) d.GetWaitTimeoutMs(tick += 601);
            int count = _writes;
            if (d.GetWaitTimeoutMs(tick + 10000) != Timeout.Infinite || count != _writes)
                return "automatic replay did not settle";
            if (_failure is not null) return _failure;
            var target = d.GetDesktopState().Target;
            if (_expected is not { } latest) return target is null ? null : "terminal rejection resurrected";
            if (target != (latest.Width, latest.Height, latest.Scale)) return "latest target cleared";
            return _last == latest ? null : "latest target never sent";
        }
    }

    [TestMethod]
    [DataRow(false, 0, 200)]
    [DataRow(false, 199, 1)]
    [DataRow(false, 200, -1)]
    [DataRow(false, 599, -1)]
    [DataRow(false, 600, -1)]
    [DataRow(false, -1, -1)]
    [DataRow(true, 0, 200)]
    [DataRow(true, 199, 1)]
    [DataRow(true, 200, -1)]
    [DataRow(true, 599, -1)]
    [DataRow(true, 600, -1)]
    [DataRow(true, -1, -1)]
    public void ThrottleUsesTimeSinceActualWrite(bool queued, int delta, int remaining)
    {
        var p = new DisplayProbe();
        var d = p.Display;
        d.RequestResize(1280, 720, 100, 1000);
        ulong now = (ulong)(1000 + delta);
        if (queued) d.QueueResize(1921, 1080, 175);
        else d.RequestResize(1921, 1080, 175, now);
        Assert.HasCount(queued || remaining > 0 ? 1 : 2, p.Sent);
        Assert.AreEqual(remaining, d.GetWaitTimeoutMs(now));
        if (remaining > 0)
        {
            Assert.HasCount(1, p.Sent);
            Assert.AreEqual(Timeout.Infinite, d.GetWaitTimeoutMs(1200));
        }
        CollectionAssert.AreEqual(new[] { s_initial, s_queued }, p.Sent);
        Assert.AreEqual(Timeout.Infinite, d.GetWaitTimeoutMs(10000));
    }

    [TestMethod]
    [DataRow(0, 600)]
    [DataRow(199, 401)]
    [DataRow(200, 400)]
    [DataRow(599, 1)]
    [DataRow(600, -1)]
    [DataRow(601, -1)]
    [DataRow(-1, -1)]
    public void UnconfirmedDeadlineFiresOnceEvenOnClockRollback(int delta, int wait)
    {
        var p = new DisplayProbe();
        var d = p.Display;
        d.OnGraphicsReset(1024, 768);
        d.OnLoginCompleted();
        d.RequestResize(1600, 900, 125, 1000);
        Assert.AreEqual(wait, d.GetWaitTimeoutMs((ulong)(1000 + delta)));
        Assert.HasCount(wait > 0 ? 1 : 2, p.Sent);
        Assert.AreEqual(Timeout.Infinite, d.GetWaitTimeoutMs(1600));
        Assert.AreEqual(Timeout.Infinite, d.GetWaitTimeoutMs(ulong.MaxValue));
        CollectionAssert.AreEqual(new[] { s_direct, s_direct }, p.Sent);
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(199)]
    [DataRow(200)]
    [DataRow(599)]
    [DataRow(600)]
    public void MatchingResetWinsBeforeTimerDispatch(int delta)
    {
        var p = new DisplayProbe();
        var d = p.Display;
        d.OnGraphicsReset(1024, 768);
        d.OnLoginCompleted();
        d.RequestResize(1600, 900, 125, 1000);
        d.OnGraphicsReset(1600, 900);
        d.OnInteractiveDesktopReady();
        d.OnDesktopFrame();
        d.RequestResize(1601, 900, 125, (ulong)(1000 + delta));
        Assert.AreEqual(Timeout.Infinite, d.GetWaitTimeoutMs((ulong)(1000 + delta)));
        Assert.AreEqual(Timeout.Infinite, d.GetWaitTimeoutMs(10000));
        Assert.AreEqual(s_direct, p.Sent.Single());
    }
}

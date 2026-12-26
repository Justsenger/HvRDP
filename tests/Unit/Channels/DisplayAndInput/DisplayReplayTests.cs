using HvRDP.Channels;

namespace HvRDP.Tests.DisplayAndInput;

[TestClass]
public sealed class DisplayReplayTests
{
    [TestMethod]
    [DataRow("LFM", 2)]
    [DataRow("LMF", 2)]
    [DataRow("FLM", 3)]
    [DataRow("FML", 2)]
    [DataRow("MLF", 1)]
    [DataRow("MFL", 1)]
    public void TemporaryRejectionOpensOnlyAtInteractiveOrLoggedInFrame(string order, int turn)
    {
        var p = new DisplayProbe();
        var d = p.Display;
        d.RequestResize(1280, 720, 100, 100);
        d.RejectResize(0x15);
        d.QueueResize(1600, 900, 125);
        d.RequestResize(1921, 1080, 175, 400);
        d.OnDataReceived(DisplayProbe.Caps());
        Assert.HasCount(1, p.Sent);
        int signals = p.Signals;
        for (int i = 0; i < order.Length; i++)
        {
            switch (order[i])
            {
                case 'L': d.OnLoginCompleted(); break;
                case 'F': d.OnDesktopFrame(); break;
                case 'M': d.OnInteractiveDesktopReady(); break;
            }
            Assert.HasCount(i < turn ? 1 : 2, p.Sent);
            Assert.AreEqual(signals + (i + 1 >= turn ? 1 : 0), p.Signals);
            Assert.AreEqual(Timeout.Infinite, d.GetWaitTimeoutMs((ulong)(600 + i * 200)));
            Assert.HasCount(i + 1 < turn ? 1 : 2, p.Sent);
        }
        d.DrainPendingEventsOutsideLocks();
        CollectionAssert.AreEqual(new uint[] { 0x15 }, p.Errors);
        Assert.AreEqual(new Layout(1920, 1080, 175), p.Sent[^1]);
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(false, true)]
    [DataRow(true, true)]
    public void LateInvalidParameterCannotCancelUnsentIntent(bool scaleOnly, bool close)
    {
        var p = new DisplayProbe();
        var d = p.Display;
        d.RequestResize(1280, 720, 100, 1000);
        var next = scaleOnly ? new Layout(1280, 720, 150) : new Layout(1600, 900, 150);
        d.QueueResize(next.Width, next.Height, next.Scale);
        if (close) d.OnClose();
        d.RejectResize(0x57);
        if (close) p.Open(2);
        d.OnInteractiveDesktopReady();
        d.GetWaitTimeoutMs(2000);
        d.DrainPendingEventsOutsideLocks();
        Assert.AreEqual(0x57u, p.Errors.Last());
        CollectionAssert.AreEqual(new Layout[] { new(1280, 720, 100), next }, p.Sent);
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(199)]
    [DataRow(599)]
    public void RebindingCannotSilenceOutstandingWatchdog(int elapsed)
    {
        var p = new DisplayProbe();
        var d = p.Display;
        d.OnGraphicsReset(1024, 768);
        d.OnLoginCompleted();
        d.RequestResize(1600, 900, 150, 1000);
        Assert.AreEqual(600 - elapsed, d.GetWaitTimeoutMs((ulong)(1000 + elapsed)));
        d.OnClose();
        Assert.AreEqual(Timeout.Infinite, d.GetWaitTimeoutMs(1600));
        List<Layout> fresh = [];
        d.AcceptChannel(7, bytes => fresh.Add(Layout.Decode(bytes)));
        d.OnOpen();
        d.OnDataReceived(DisplayProbe.Caps());
        ulong now = (ulong)Environment.TickCount64;
        d.GetWaitTimeoutMs(now + 601);
        Assert.HasCount(1, p.Sent);
        Assert.IsNotEmpty(fresh, "The new binding never retried an unconfirmed layout.");
        Assert.IsTrue(fresh.All(x => x == new Layout(1600, 900, 150)));
        d.OnGraphicsReset(1600, 900);
        Assert.AreEqual(Timeout.Infinite, d.GetWaitTimeoutMs(now + 5000));
    }

    [TestMethod]
    [DataRow(0x15, true)]
    [DataRow(0x15, false)]
    [DataRow(0x57, true)]
    [DataRow(0x57, false)]
    [DataRow(0, true)]
    [DataRow(0, false)]
    public void RepeatedClampAndRejectionEventuallyGoIdle(int error, bool monitorFirst)
    {
        var p = new DisplayProbe();
        var d = p.Display;
        d.OnGraphicsReset(1024, 768);
        d.OnLoginCompleted();
        d.RequestResize(1920, 1080, 150, 1000);
        int replies = 0;
        for (int i = 1; i <= 128; ++i)
        {
            if (p.Sent.Count != replies)
            {
                replies++;
                if (error != 0) d.RejectResize((uint)error);
            }
            if (monitorFirst) d.OnInteractiveDesktopReady();
            d.OnGraphicsReset(1024, 768);
            d.OnDesktopFrame();
            if (!monitorFirst) d.OnInteractiveDesktopReady();
            d.GetWaitTimeoutMs((ulong)(1000 + i * 601));
        }
        d.DrainPendingEventsOutsideLocks();
        Assert.HasCount(error == 0 ? 0 : replies, p.Errors);
        Assert.IsTrue(p.Errors.All(code => code == error));
        Assert.IsTrue(p.Sent.All(x => x == new Layout(1920, 1080, 150)));
        // At most the original, reset, monitor, watchdog and a temporary retry for each.
        Assert.IsTrue(p.Sent.Count <= (error == 0x15 ? 8 : 4));
        if (error == 0x57) Assert.HasCount(1, p.Sent);
        else Assert.IsTrue(p.Sent.Count >= 2);
        Assert.AreEqual(Timeout.Infinite, d.GetWaitTimeoutMs(100000));
        Assert.AreEqual(replies, p.Sent.Count);
    }

    [TestMethod]
    [DataRow(125u, false)]
    [DataRow(500u, false)]
    [DataRow(101u, true)]
    [DataRow(250u, true)]
    public void ScaleOnlyRequiresNoFurtherSurfaceReset(uint scale, bool queued)
    {
        var p = new DisplayProbe();
        var d = p.Display;
        d.OnLoginCompleted();
        d.RequestResize(1920, 1080, 100, 0);
        d.OnGraphicsReset(1920, 1080);
        if (queued) d.QueueResize(1921, 1080, scale);
        else d.RequestResize(1921, 1080, scale, 199);
        Assert.AreEqual(1, d.GetWaitTimeoutMs(199));
        Assert.AreEqual(Timeout.Infinite, d.GetWaitTimeoutMs(200));
        d.OnInteractiveDesktopReady();
        d.OnDesktopFrame();
        d.QueueResize(1920, 1080, scale);
        d.RequestResize(1921, 1080, scale, 800);
        Assert.AreEqual(Timeout.Infinite, d.GetWaitTimeoutMs(8000));
        CollectionAssert.AreEqual(new Layout[] { new(1920, 1080, 100), new(1920, 1080, scale) }, p.Sent);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void DirectAndQueuedStormWhileSenderIsInFlight(bool replaceBinding)
    {
        var sent = new List<Layout>();
        var d = new DispChannel(static () => { });
        d.AcceptChannel(1, bytes =>
        {
            sent.Add(Layout.Decode(bytes));
            if (sent.Count != 1) return;
            if (replaceBinding) d.OnClose();
            for (int i = 0; i < 1024; i++)
                d.QueueResize(1200 + i, 800 + i, (uint)(100 + i % 401));
            d.RequestResize(1601, 900, 225, 1001);
            if (replaceBinding)
            {
                d.AcceptChannel(2, data => sent.Add(Layout.Decode(data)));
                d.OnOpen();
                d.OnDataReceived(DisplayProbe.Caps());
            }
        });
        d.OnOpen();
        d.OnDataReceived(DisplayProbe.Caps());
        d.RequestResize(1280, 720, 100, 1000);
        d.GetWaitTimeoutMs(1200);
        d.OnGraphicsReset(1600, 900);
        d.OnInteractiveDesktopReady();
        d.GetWaitTimeoutMs(5000);
        CollectionAssert.AreEqual(new Layout[] { new(1280, 720, 100), new(1600, 900, 225) }, sent);
    }
}

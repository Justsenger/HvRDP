using HvRDP.Channels;

namespace HvRDP.Tests;

[TestClass]
public sealed class DisplayRetryTests
{
    private static ReadOnlySpan<byte> Caps => [5,0,0,0, 20,0,0,0, 1,0,0,0, 0,16,0,0, 112,8,0,0];

    private static void Bind(DispChannel display, List<byte[]> sent)
    {
        var channel = display.AcceptChannel(7, bytes => sent.Add(bytes.ToArray()))!;
        channel.OnOpen();
        channel.OnDataReceived(Caps);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void TemporaryRejectionWaitsForLoginAndFrameAndUsesLatestIntent(bool changed)
    {
        List<byte[]> sent = [];
        List<uint> errors = [];
        var display = new DispChannel(static () => { }, errors.Add);
        Bind(display, sent);
        display.RequestResize(1280, 720, 100, 1000);
        display.RejectResize(0x15);
        if (changed)
        {
            display.RequestResize(1440, 900, 125, 1300);
            display.RequestResize(1921, 1080, 175, 1400);
        }
        display.OnDesktopFrame();
        display.OnDataReceived(Caps);
        display.DrainPendingEventsOutsideLocks();
        CollectionAssert.AreEqual(new uint[] { 0x15 }, errors);
        Assert.AreEqual(Timeout.Infinite, display.GetWaitTimeoutMs(1500));
        display.OnLoginCompleted();
        Assert.AreEqual(Timeout.Infinite, display.GetWaitTimeoutMs(1700));
        Assert.HasCount(1, sent);

        display.OnDesktopFrame();
        Assert.AreEqual(Timeout.Infinite, display.GetWaitTimeoutMs(2000));
        var target = changed ? (1920, 1080, 175u) : (1280, 720, 100u);
        CollectionAssert.AreEqual(DispChannel.BuildMonitorLayoutPdu(target.Item1, target.Item2, target.Item3), sent[1]);
        display.OnLoginCompleted();
        display.OnDesktopFrame();
        display.RejectResize(0x15);
        display.GetWaitTimeoutMs(3000);
        Assert.HasCount(2, sent);
    }

    [TestMethod]
    public void MissingChannelReplaysOnceOnValidCapsAndDeduplicatesWidthHeightAndDpi()
    {
        List<byte[]> sent = [];
        List<uint> errors = [];
        var display = new DispChannel(static () => { }, errors.Add);
        display.RequestResize(1280, 720, 125, 100);
        display.RequestResize(1601, 900, 175, 200);
        display.OnLoginCompleted();
        display.OnDesktopFrame();
        display.GetWaitTimeoutMs(1000);
        Assert.IsEmpty(sent);
        Bind(display, sent);
        // A delayed notification must not cause another attempt.
        display.DrainPendingEventsOutsideLocks();
        CollectionAssert.AreEqual(new uint[] { 0x15 }, errors);
        CollectionAssert.AreEqual(DispChannel.BuildMonitorLayoutPdu(1600, 900, 175), sent.Single());
        ulong tick = (ulong)Environment.TickCount64;
        display.RequestResize(1600, 900, 175, tick + 5);
        display.RequestResize(1601, 900, 175, tick + 500);
        display.OnDataReceived(Caps);
        display.GetWaitTimeoutMs(tick + 1000);
        Assert.HasCount(1, sent);
        display.RequestResize(1600, 900, 200, tick + 1500);
        Assert.HasCount(2, sent);
        CollectionAssert.AreEqual(DispChannel.BuildMonitorLayoutPdu(1600, 900, 200), sent[1]);
    }

    [TestMethod]
    public void InterleavedInputAndRejectionCannotRestoreAnOlderLayout()
    {
        List<byte[]> sent = [];
        var display = new DispChannel(static () => { });
        Bind(display, sent);
        display.RequestResize(1280, 720, 100, 1000);
        display.QueueResize(1400, 800, 125);
        display.RejectResize(0x15);
        for (int i = 0; i < 512; i++)
            display.QueueResize(1600 + i, 900, 175);
        Assert.HasCount(1, sent);
        display.OnLoginCompleted();
        display.OnDesktopFrame();
        display.GetWaitTimeoutMs(2000);
        display.QueueResize(2110, 900, 175);
        display.GetWaitTimeoutMs(3000);
        Assert.HasCount(2, sent);
        CollectionAssert.AreEqual(DispChannel.BuildMonitorLayoutPdu(2110, 900, 175), sent[1]);
    }

    [TestMethod]
    public void ClosingDuringThrottleTransfersOnlyThePendingLayoutToTheNewChannel()
    {
        List<byte[]> old = [], fresh = [];
        var display = new DispChannel(static () => { });
        Bind(display, old);
        display.RequestResize(1280, 720, 100, 1000);
        display.RequestResize(1600, 900, 125, 1010);
        display.OnClose();
        Bind(display, fresh);
        display.OnLoginCompleted();
        display.OnDesktopFrame();
        display.GetWaitTimeoutMs(9999);
        Assert.HasCount(1, old);
        CollectionAssert.AreEqual(DispChannel.BuildMonitorLayoutPdu(1600, 900, 125), fresh.Single());
    }

    [TestMethod]
    [DataRow(0x57)]
    [DataRow(5)]
    public void PermanentFailureCancelsRetryAcrossDesktopAndChannelTransitions(int error)
    {
        List<byte[]> sent = [];
        var display = new DispChannel(static () => { });
        Bind(display, sent);
        display.RequestResize(1280, 720, 100, 100);
        display.RejectResize(0x15);
        display.RejectResize((uint)error);
        display.OnLoginCompleted();
        display.OnDesktopFrame();
        display.OnClose();
        Bind(display, sent);
        display.GetWaitTimeoutMs(5000);
        Assert.HasCount(1, sent);
        Assert.IsNull(display.GetDesktopState().Target);
        display.RequestResize(1280, 720, 125, 5500);
        Assert.HasCount(2, sent);
    }

    [TestMethod]
    public void CapsCanInvalidateDeferredIntentAndThrottleStillAppliesToRetry()
    {
        List<uint> errors = [];
        List<byte[]> sent = [];
        var display = new DispChannel(static () => { }, errors.Add);
        display.RequestResize(4096, 3000, 100, 100);
        Bind(display, sent);
        display.DrainPendingEventsOutsideLocks();
        CollectionAssert.AreEqual(new uint[] { 0x15, 0x57 }, errors);
        Assert.IsEmpty(sent);
        display.RequestResize(1600, 900, 125, 1000);
        display.RejectResize(0x15);
        display.OnLoginCompleted();
        display.OnDesktopFrame();
        Assert.AreEqual(150, display.GetWaitTimeoutMs(1050));
        Assert.HasCount(1, sent);
        Assert.AreEqual(Timeout.Infinite, display.GetWaitTimeoutMs(1200));
        Assert.HasCount(2, sent);
    }

    [TestMethod]
    public void PostLoginServerGraphicsResetToInitialSizeReplaysTargetOnceAndCoalescesCallerRetry()
    {
        List<byte[]> sent = [];
        List<uint> errors = [];
        var display = new DispChannel(static () => { }, errors.Add);

        // Pre-login resize while disp DVC is closed -> 0x15 queued as NotReady.
        display.RequestResize(1152, 864, 125, 100);
        display.DrainPendingEventsOutsideLocks();
        CollectionAssert.AreEqual(new uint[] { 0x15 }, errors);

        // Login completes; at T+9ms disp opens and early frame triggers initial replay (1152x864 @ 125%).
        display.OnLoginCompleted();
        display.OnDesktopFrame();
        Bind(display, sent);
        ulong tick = (ulong)Environment.TickCount64;
        Assert.HasCount(1, sent);
        CollectionAssert.AreEqual(DispChannel.BuildMonitorLayoutPdu(1152, 864, 125), sent[0]);

        // At T+136ms (as observed on Windows 11 22631), the new user desktop resets its initial surface to 1024x768.
        display.OnGraphicsReset(1024, 768);
        // Downstream LoginDisplayRetry also calls RequestResize(1152, 864, 125) when cliprdr becomes ready at T+170ms.
        display.RequestResize(1152, 864, 125, tick + 170);
        // Still throttled inside the 200ms debounce window.
        int remaining = display.GetWaitTimeoutMs(tick + 170);
        Assert.IsTrue(remaining is > 0 and <= 30, $"Expected positive throttle remainder <= 30ms, got {remaining}.");
        Assert.HasCount(1, sent);

        // Once the 200ms debounce window elapses, coalesced post-reset replay fires and arms the 600ms confirmation watchdog.
        Assert.AreEqual(600, display.GetWaitTimeoutMs(tick + 220));
        Assert.HasCount(2, sent);
        CollectionAssert.AreEqual(DispChannel.BuildMonitorLayoutPdu(1152, 864, 125), sent[1]);

        // Once server confirms ResetGraphics(1152, 864), watchdog disarms; a later conflicting reset without a new user request
        // does not re-trigger _resetReplayed, while an explicit caller retry is still honored.
        display.OnGraphicsReset(1152, 864);
        Assert.AreEqual(Timeout.Infinite, display.GetWaitTimeoutMs(tick + 300));
        display.OnGraphicsReset(1024, 768);
        Assert.AreEqual(600, display.GetWaitTimeoutMs(tick + 220));
        Assert.HasCount(2, sent);
        display.RequestResize(1152, 864, 125, tick + 600);
        Assert.HasCount(3, sent);
    }

    [TestMethod]
    public void SilentPostLoginDropWithoutGraphicsResetDoesNotSwallowMonitorReadyOrCallerRetry()
    {
        List<byte[]> sent = [];
        List<uint> errors = [];
        var display = new DispChannel(static () => { }, errors.Add);

        // Initial pre-login surface is 1024x768; pre-login resize 1152x864@125% is queued as 0x15.
        display.OnGraphicsReset(1024, 768);
        display.RequestResize(1152, 864, 125, 100);
        display.DrainPendingEventsOutsideLocks();
        CollectionAssert.AreEqual(new uint[] { 0x15 }, errors);

        // As observed on Windows Server 2022 (20348): login completes, disp opens at T+89ms and sends 1152x864@125%,
        // and the server silently ignores it during session transition without emitting ANY new ResetGraphics PDU!
        display.OnLoginCompleted();
        display.OnDesktopFrame();
        Bind(display, sent);
        ulong tick = (ulong)Environment.TickCount64;
        Assert.HasCount(1, sent);
        CollectionAssert.AreEqual(DispChannel.BuildMonitorLayoutPdu(1152, 864, 125), sent[0]);

        // At T+69ms after disp send, cliprdr CB_MONITOR_READY arrives (OnInteractiveDesktopReady) AND
        // downstream LoginDisplayRetry calls RequestResize(1152, 864, 125): neither is swallowed, and both coalesce.
        display.OnInteractiveDesktopReady();
        display.RequestResize(1152, 864, 125, tick + 69);
        int remaining = display.GetWaitTimeoutMs(tick + 69);
        Assert.IsTrue(remaining is > 0 and <= 131, $"Expected debounce remainder <= 131ms, got {remaining}.");
        Assert.HasCount(1, sent);

        // At T+210ms, coalesced replay fires once.
        Assert.AreEqual(600, display.GetWaitTimeoutMs(tick + 210));
        Assert.HasCount(2, sent);
        CollectionAssert.AreEqual(DispChannel.BuildMonitorLayoutPdu(1152, 864, 125), sent[1]);

        // Once 20348 confirms with ResetGraphics(1152, 864), duplicate RequestResize calls are deduplicated cleanly.
        display.OnGraphicsReset(1152, 864);
        Assert.AreEqual(Timeout.Infinite, display.GetWaitTimeoutMs(tick + 500));
        display.RequestResize(1152, 864, 125, tick + 500);
        Assert.HasCount(2, sent);
    }
}

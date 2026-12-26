using System.Text;
using static HvRDP.Channels.CliprdrChannel;
using static HvRDP.Tests.ClipboardFiles.ClipboardPeer;

namespace HvRDP.Tests.ClipboardFiles;

[TestClass]
public sealed class ListAcknowledgementTests
{
    [TestMethod]
    public void EarliestDeadlineWinsAndExpiringListKeepsRemoteTimerArmed()
    {
        using var peer = new ClipboardPeer();
        Assert.IsTrue(peer.Clip.SetClipboard(new("local")));
        peer.Offer((CfUnicodeText, null));
        ulong deadline = peer.ListStart + 3000;
        Assert.AreEqual(1, peer.Tick(deadline - 1));
        ulong elapsed = deadline > peer.RemoteStart ? deadline - peer.RemoteStart : 0;
        Assert.AreEqual(30000 - (int)elapsed, peer.Tick(deadline));
        Assert.IsTrue(peer.Clip.IsAvailable);
        peer.Ack();
        Assert.AreEqual(1, peer.Tick(peer.RemoteStart + 29999));
        Assert.AreEqual(Timeout.Infinite, peer.Tick(peer.RemoteStart + 30000));
        Assert.IsFalse(peer.Clip.IsAvailable);
        peer.Data(Encoding.Unicode.GetBytes("late\0"));
        peer.Drain();
        Assert.IsTrue(peer.Clip.IsAvailable);
        Assert.IsEmpty(peer.Snapshots);
    }

    [TestMethod]
    public async Task FileQueuedBehindStreamHasABoundedDeadlineAndCannotBeRevivedByDrain()
    {
        using var peer = new ClipboardPeer();
        uint epoch = peer.Remote();
        var range = peer.Clip.ReadRemoteFileRangeAsync(epoch, 0, 0, 1);
        var request = peer.Sent(CbFileContentsRequest).Single();
        peer.Clear();
        ulong before = (ulong)Environment.TickCount64;
        var ack = peer.Announce();
        ulong after = (ulong)Environment.TickCount64;
        ulong deadline = peer.QueuedDeadline;
        Assert.IsTrue(before + 33000 <= deadline && deadline <= after + 33000);
        Assert.AreEqual(1, peer.Tick(deadline - 1));
        Assert.IsFalse(ack.IsCompleted);
        Assert.AreEqual(Timeout.Infinite, peer.Tick(deadline));
        Assert.IsFalse(await ack.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.IsEmpty(peer.Types);
        peer.Reply(request.Word(), [71]);
        CollectionAssert.AreEqual(new byte[] { 71 }, await range.WaitAsync(TimeSpan.FromSeconds(5)));
        CollectionAssert.AreEqual(new[] { CbUnlockClipData }, peer.Types);
        Assert.AreEqual(request.Word(24), peer.Sent(CbUnlockClipData).Single().Word());
        Assert.IsFalse(peer.Clip.PasteCurrentFiles());
    }

    [TestMethod]
    [DataRow("ack-first")]
    [DataRow("drain-first")]
    [DataRow("timeout-first")]
    public async Task DeferredTextRequiresBothPriorListAndStreamToFinish(string order)
    {
        using var peer = new ClipboardPeer();
        Assert.IsTrue(peer.Clip.SetClipboard(new("first")));
        uint epoch = peer.Remote();
        var range = peer.Clip.ReadRemoteFileRangeAsync(epoch, 0, 0, 1);
        var request = peer.Sent(CbFileContentsRequest).Single();
        peer.Clear();
        Assert.IsTrue(peer.Clip.SetClipboard(new("second")));
        if (order == "ack-first")
            peer.Ack();
        if (order == "timeout-first")
            peer.Tick(peer.ListStart + 3000);
        Assert.IsEmpty(peer.Types);
        peer.Reply(request.Word(), [9]);
        CollectionAssert.AreEqual(new byte[] { 9 }, await range.WaitAsync(TimeSpan.FromSeconds(5)));
        if (order == "drain-first")
        {
            CollectionAssert.AreEqual(new[] { CbUnlockClipData }, peer.Types);
            peer.Ack();
        }
        CollectionAssert.AreEqual(new[] { CbUnlockClipData, CbFormatList }, peer.Types);
        Assert.AreEqual(request.Word(24), peer.Sent(CbUnlockClipData).Single().Word());
        if (order == "timeout-first")
        {
            peer.Ack();
            Assert.AreEqual(1, peer.Tick(peer.ListStart + 2999));
        }
        peer.Ack();
        Assert.AreEqual(Timeout.Infinite, peer.Tick(ulong.MaxValue));
        peer.Request(CfUnicodeText);
        Assert.AreEqual("second\0", Encoding.Unicode.GetString(peer.Sent(CbFormatDataResponse).Single().Body));
    }

    [TestMethod]
    public void InitialEmptyListHasNoAckDeadline()
    {
        using var peer = new ClipboardPeer(ready: false);
        Assert.IsFalse(peer.Clip.SetClipboard(new("before")));
        Assert.IsFalse(peer.Clip.PasteCurrentFiles());
        peer.Receive(CbMonitorReady);
        CollectionAssert.AreEqual(new[] { CbClipCaps, CbFormatList }, peer.Types);
        Assert.AreEqual(0, peer.Sent(CbFormatList).Single().Body.Length);
        Assert.AreEqual(Timeout.Infinite, peer.Tick(ulong.MaxValue));
        peer.Ack();
        Assert.IsTrue(peer.Clip.SetClipboard(new("after")));
        Assert.HasCount(2, peer.Sent(CbFormatList));
    }

    [TestMethod]
    [DataRow(-1, 3000)]
    [DataRow(0, 3000)]
    [DataRow(2999, 1)]
    [DataRow(3000, Timeout.Infinite)]
    [DataRow(3001, Timeout.Infinite)]
    public async Task FileAnnouncementExpiresOnlyAtDeadline(int delta, int expected)
    {
        using var peer = new ClipboardPeer();
        Task<bool> announced = peer.Announce();
        ulong now = delta < 0 ? peer.ListStart - 1 : peer.ListStart + (ulong)delta;
        Assert.AreEqual(expected, peer.Tick(now));
        Assert.IsFalse(peer.Clip.PasteCurrentFiles());
        if (delta < 3000)
            Assert.IsFalse(announced.IsCompleted);
        peer.Ack();
        Assert.AreEqual(delta < 3000, await announced.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.AreEqual(delta < 3000, peer.Clip.PasteCurrentFiles());
        Assert.AreEqual(delta < 3000 ? 1 : 0, peer.Pastes);
    }

    [TestMethod]
    public void RepeatedTextUpdatesCoalesceAtThreeSecondsAndKeepOnlyTheLastValue()
    {
        using var peer = new ClipboardPeer();
        Assert.IsTrue(peer.Clip.SetClipboard(new(PngBytes: new byte[] { 1 })));
        ulong start = peer.ListStart;
        for (int index = 0; index < 128; ++index)
            Assert.IsTrue(peer.Clip.SetClipboard(new($"update-{index}")));
        Assert.AreEqual(1, peer.Tick(start + 2999));
        Assert.HasCount(1, peer.Sent(CbFormatList));
        Assert.AreEqual(3000, peer.Tick(start + 3000));
        Assert.HasCount(2, peer.Sent(CbFormatList));
        CollectionAssert.AreEqual(LongList((CfUnicodeText, null)), peer.Sent(CbFormatList)[1].Body.ToArray());
        peer.Request(CfUnicodeText);
        peer.Request(LocalFormatPng);
        var replies = peer.Sent(CbFormatDataResponse);
        Assert.AreEqual("update-127\0", Encoding.Unicode.GetString(replies[0].Body));
        Assert.AreEqual(CbResponseFail, replies[1].Flags);
        peer.Ack();
        Assert.AreEqual(1, peer.Tick(start + 5999));
        peer.Ack();
        Assert.AreEqual(Timeout.Infinite, peer.Tick(start + 6000));
    }

    [TestMethod]
    public async Task FileBurstWithoutAckCompletesAllSupersededAndQueuedTasks()
    {
        using var peer = new ClipboardPeer();
        Task<bool>[] pending = Enumerable.Range(0, 64).Select(i => peer.Announce($"f-{i}.bin")).ToArray();
        ulong start = peer.ListStart;
        var stale = await Task.WhenAll(pending[..^1]).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsFalse(stale.Any(value => value));
        Assert.AreEqual(3000, peer.Tick(start + 3000));
        Assert.AreEqual(1, peer.Tick(start + 5999));
        Assert.IsFalse(pending[^1].IsCompleted);
        Assert.AreEqual(Timeout.Infinite, peer.Tick(start + 6000));
        Assert.IsFalse(await pending[^1].WaitAsync(TimeSpan.FromSeconds(5)));
        peer.Ack();
        Assert.HasCount(1, peer.Sent(CbFormatList));
        Assert.IsFalse(peer.Clip.PasteCurrentFiles());
        peer.Request(LocalFormatFileGroupDescriptorW);
        Assert.AreEqual(CbResponseFail, peer.Sent(CbFormatDataResponse).Single().Flags);
    }

    [TestMethod]
    [DataRow(CbResponseOk)]
    [DataRow(CbResponseFail)]
    public async Task LateTextAckOnlyReleasesTheQueuedFileList(ushort lateStatus)
    {
        using var peer = new ClipboardPeer();
        Assert.IsTrue(peer.Clip.SetClipboard(new("old")));
        Task<bool> queued = peer.Announce("latest.bin");
        peer.Tick(peer.ListStart + 3000);
        Assert.HasCount(1, peer.Sent(CbFormatList));
        peer.Ack(lateStatus);
        Assert.HasCount(2, peer.Sent(CbFormatList));
        Assert.IsFalse(queued.IsCompleted);
        Assert.IsFalse(peer.Clip.PasteCurrentFiles());
        peer.Ack();
        Assert.IsTrue(await queued.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.IsTrue(peer.Clip.PasteCurrentFiles());
        peer.Request(LocalFormatFileGroupDescriptorW);
        CollectionAssert.AreEqual(SerializeFileGroupDescriptorW([Entry("latest.bin", 1)]),
            peer.Sent(CbFormatDataResponse).Single().Body.ToArray());
    }

    [TestMethod]
    public async Task AllExpiredReplySlotsMustDrainBeforeNextFileList()
    {
        using var peer = new ClipboardPeer();
        for (int i = 0; i < 2; i++)
        {
            Assert.IsTrue(peer.Clip.SetClipboard(new($"old-{i}")));
            peer.Tick(peer.ListStart + 3000);
            Assert.IsFalse(await peer.Announce().WaitAsync(TimeSpan.FromSeconds(5)));
        }
        peer.Ack();
        Assert.IsFalse(await peer.Announce().WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.HasCount(2, peer.Sent(CbFormatList));
        peer.Ack();
        var latest = peer.Announce();
        Assert.HasCount(3, peer.Sent(CbFormatList));
        peer.Ack();
        Assert.IsTrue(await latest.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.IsTrue(peer.Clip.PasteCurrentFiles());
    }

    [TestMethod]
    public async Task InterleavedUpdatesCannotLetAnOldAckAuthorizeNewFiles()
    {
        using var peer = new ClipboardPeer();
        var first = peer.Announce("first");
        for (int i = 0; i < 24; i++)
        {
            Task<bool> replaced = peer.Announce($"replaced-{i}");
            Assert.IsTrue(peer.Clip.SetClipboard(new($"text-{i}")));
            Assert.IsFalse(await replaced.WaitAsync(TimeSpan.FromSeconds(5)));
        }
        Task<bool> last = peer.Announce("last");
        Assert.IsFalse(await first.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.HasCount(1, peer.Sent(CbFormatList));
        peer.Ack();
        Assert.HasCount(2, peer.Sent(CbFormatList));
        Assert.IsFalse(last.IsCompleted);
        Assert.IsFalse(peer.Clip.PasteCurrentFiles());
        peer.Ack();
        Assert.IsTrue(await last.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.IsTrue(peer.Clip.PasteCurrentFiles());
        Assert.AreEqual(1, peer.Pastes);
    }

    [TestMethod]
    [DataRow((ushort)0)]
    [DataRow(CbResponseFail)]
    [DataRow((ushort)(CbResponseOk | CbResponseFail))]
    public async Task UnsuccessfulReplyNeverEnablesPasteEvenAfterDuplicateSuccess(ushort flags)
    {
        using var peer = new ClipboardPeer();
        var announced = peer.Announce();
        peer.Ack(flags);
        peer.Ack();
        Assert.IsFalse(await announced.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.IsFalse(peer.Clip.PasteCurrentFiles());
        Assert.AreEqual(0, peer.Pastes);
    }

    [TestMethod]
    [DataRow("revoke", false)]
    [DataRow("revoke", true)]
    [DataRow("text", false)]
    [DataRow("text", true)]
    [DataRow("remote", false)]
    [DataRow("remote", true)]
    [DataRow("disconnect", false)]
    [DataRow("disconnect", true)]
    public async Task InvalidationClosesPasteBeforeOrAfterConfirmation(string action, bool confirmed)
    {
        using var peer = new ClipboardPeer();
        var announced = peer.Announce();
        Assert.IsFalse(peer.Clip.PasteCurrentFiles());
        if (confirmed)
        {
            peer.Ack();
            Assert.IsTrue(await announced.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.IsTrue(peer.Clip.PasteCurrentFiles());
        }
        switch (action)
        {
            case "revoke": peer.Clip.RevokeFiles(); break;
            case "text": Assert.IsTrue(peer.Clip.SetClipboard(new("replacement"))); break;
            case "remote": peer.Offer((0xCF00, "Other")); break;
            case "disconnect": peer.Clip.OnDisconnected(); break;
            default: Assert.Fail(action); break;
        }
        if (!confirmed)
            Assert.IsFalse(await announced.WaitAsync(TimeSpan.FromSeconds(5)));
        if (action != "disconnect")
            peer.Ack();
        Assert.IsFalse(peer.Clip.PasteCurrentFiles());
        Assert.AreEqual(confirmed ? 1 : 0, peer.Pastes);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task CancelledAnnouncementCannotBeRevivedByAck(bool queued)
    {
        using var peer = new ClipboardPeer();
        using var cancel = new CancellationTokenSource();
        if (queued)
            Assert.IsTrue(peer.Clip.SetClipboard(new("older")));
        var task = peer.Announce(token: cancel.Token);
        cancel.Cancel();
        var error = await Throws<OperationCanceledException>(task).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(cancel.Token, error.CancellationToken);
        peer.Ack();
        Assert.HasCount(1, peer.Sent(CbFormatList));
        Assert.IsFalse(peer.Clip.PasteCurrentFiles());
        Assert.AreEqual(0, peer.Pastes);
    }

    [TestMethod]
    public async Task PasteReturnsActualInjectionResult()
    {
        using var peer = new ClipboardPeer { PasteResult = false };
        var task = peer.Announce();
        peer.Ack();
        Assert.IsTrue(await task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.IsFalse(peer.Clip.PasteCurrentFiles());
        Assert.AreEqual(1, peer.Pastes);
    }

    [TestMethod]
    public async Task NoFileCapabilityPreventsAnnouncement()
    {
        using var peer = new ClipboardPeer(CbUseLongFormatNames);
        Assert.IsFalse(await peer.Announce().WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.IsFalse(peer.Clip.PasteCurrentFiles());
        Assert.IsEmpty(peer.Types);
    }
}

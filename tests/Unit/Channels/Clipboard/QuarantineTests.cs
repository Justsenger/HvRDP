using System.Text;
using static HvRDP.Channels.CliprdrChannel;
using static HvRDP.Tests.ClipboardFiles.ClipboardPeer;

namespace HvRDP.Tests.ClipboardFiles;

[TestClass]
public sealed class QuarantineTests
{
    private static void Expire(ClipboardPeer peer)
    {
        peer.Offer((CfUnicodeText, null));
        Assert.AreEqual(CfUnicodeText, peer.Sent(CbFormatDataRequest).Single().Word());
        Assert.AreEqual(Timeout.Infinite, peer.Tick(peer.RemoteStart + 30_000));
        peer.Drain();
        Assert.IsFalse(peer.Clip.IsAvailable);
        Assert.IsFalse(peer.Clip.SupportsStreamingFiles);
        peer.Clear();
    }

    [TestMethod]
    [DataRow(-1, 30000)]
    [DataRow(0, 30000)]
    [DataRow(29999, 1)]
    [DataRow(30000, Timeout.Infinite)]
    [DataRow(30001, Timeout.Infinite)]
    public void RemoteDeadlineUsesElapsedTime(int elapsed, int wait)
    {
        using var peer = new ClipboardPeer();
        peer.Offer((CfUnicodeText, null));
        ulong tick = elapsed < 0 ? peer.RemoteStart - 1 : peer.RemoteStart + (ulong)elapsed;
        Assert.AreEqual(wait, peer.Tick(tick));
        peer.Drain();
        Assert.AreEqual(elapsed < 30000, peer.Clip.IsAvailable);
        Assert.AreEqual(elapsed < 30000, peer.Clip.SupportsStreamingFiles);
        Assert.HasCount(elapsed < 30000 ? 1 : 2, peer.Availability);
    }

    [TestMethod]
    public void RepeatedReadyAndPollingCannotFreeTheUntaggedSlot()
    {
        using var peer = new ClipboardPeer();
        Expire(peer);
        for (int i = 0; i < 4; i++)
        {
            peer.Receive(CbMonitorReady);
            Assert.AreEqual(Timeout.Infinite, peer.Tick(peer.RemoteStart + 120_000));
        }
        peer.Drain();
        Assert.AreEqual(1, peer.ReadyCount);
        CollectionAssert.AreEqual(new[] { true, false }, peer.Availability);
        Assert.IsFalse(peer.Clip.SetClipboard(new("blocked")));
        Assert.IsEmpty(peer.Types);
        Assert.IsEmpty(peer.Snapshots);
    }

    [TestMethod]
    public async Task QuarantineRefusesFileOwnershipAndPaste()
    {
        using var peer = new ClipboardPeer();
        Expire(peer);
        Assert.IsFalse(await peer.Announce().WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.IsFalse(peer.Clip.PasteCurrentFiles());
        Assert.AreEqual(0, peer.Pastes);
        Assert.IsEmpty(peer.Types);
    }

    [TestMethod]
    [DataRow(true, CbResponseOk)]
    [DataRow(false, CbResponseOk)]
    [DataRow(true, CbResponseFail)]
    [DataRow(false, CbResponseFail)]
    public void LateTextNeverBecomesTheNextBitmap(bool listFirst, ushort status)
    {
        using var peer = new ClipboardPeer();
        Expire(peer);
        if (listFirst)
        {
            peer.Offer((CfDib, null));
            CollectionAssert.AreEqual(new[] { CbFormatListResponse }, peer.Types);
            Assert.IsFalse(peer.Clip.IsAvailable);
        }

        peer.Data(Encoding.Unicode.GetBytes("stale\0"), status);
        if (!listFirst)
            peer.Offer((CfDib, null));
        peer.Drain();
        CollectionAssert.AreEqual(new[] { true, false, true }, peer.Availability);
        Assert.IsTrue(peer.Clip.SupportsStreamingFiles);
        Assert.IsEmpty(peer.Snapshots);
        Assert.AreEqual(CfDib, peer.Sent(CbFormatDataRequest).Single().Word());

        byte[] bitmap = [40, 1, 2, 0];
        peer.Data(bitmap);
        peer.Drain();
        var snapshot = peer.Snapshots.Single();
        Assert.AreEqual(new HvRdpClipboardSnapshot(DibBytes: snapshot.DibBytes), snapshot);
        CollectionAssert.AreEqual(bitmap, snapshot.DibBytes!.Value.ToArray());
    }

    [TestMethod]
    public void OnlyLatestOfMultipleQuarantinedAdvertisementsIsFetched()
    {
        using var peer = new ClipboardPeer();
        Expire(peer);
        peer.Offer((0xD011, "PNG"), (CfDib, null));
        peer.Offer((DescriptorId, "FileGroupDescriptorW"));
        peer.Offer((0xD013, "HTML Format"));
        Assert.HasCount(3, peer.Sent(CbFormatListResponse));
        Assert.IsEmpty(peer.Sent(CbFormatDataRequest));
        peer.Data(Encoding.Unicode.GetBytes("old\0"));
        Assert.AreEqual(0xD013u, peer.Sent(CbFormatDataRequest).Single().Word());
        peer.Data("fresh\0"u8);
        peer.Drain();
        Assert.IsEmpty(peer.Files);
        Assert.IsEmpty(peer.Sent(CbLockClipData));
        Assert.AreEqual(4, peer.Resets.Distinct().Count());
        var result = peer.Snapshots.Single();
        Assert.IsNull(result.Text);
        Assert.IsNull(result.PngBytes);
        CollectionAssert.AreEqual("fresh"u8.ToArray(), result.HtmlBytes!.Value.ToArray());
    }

    [TestMethod]
    public void LateDescriptorCannotCreateAnEpochLockOrFileNotification()
    {
        using var peer = new ClipboardPeer();
        peer.Offer((DescriptorId, "FileGroupDescriptorW"));
        peer.Tick(peer.RemoteStart + 30_000);
        peer.Offer((CfUnicodeText, null));
        peer.Data(SerializeFileGroupDescriptorW([Entry("stale.bin")]));
        peer.Drain();
        Assert.IsEmpty(peer.Files);
        Assert.IsEmpty(peer.Sent(CbLockClipData));
        Assert.AreEqual(CfUnicodeText, peer.Sent(CbFormatDataRequest)[^1].Word());
        peer.Data(Encoding.Unicode.GetBytes("valid\0"));
        peer.Drain();
        Assert.AreEqual("valid", peer.Snapshots.Single().Text);
    }

    [TestMethod]
    public void ReplacingAPartiallyReceivedSnapshotDiscardsItsStagedText()
    {
        using var peer = new ClipboardPeer();
        peer.Offer((CfDib, null), (CfUnicodeText, null));
        Assert.AreEqual(CfUnicodeText, peer.Sent(CbFormatDataRequest).Single().Word());
        peer.Data(Encoding.Unicode.GetBytes("partial\0"));
        Assert.AreEqual(CfDib, peer.Sent(CbFormatDataRequest)[^1].Word());
        peer.Tick(peer.RemoteStart + 30_000);
        peer.Offer((0xD014, "PNG"));
        peer.Data([7, 8]);
        peer.Drain();
        Assert.IsEmpty(peer.Snapshots);
        peer.Data([1, 2]);
        peer.Drain();
        var snapshot = peer.Snapshots.Single();
        Assert.IsNull(snapshot.Text);
        Assert.IsNull(snapshot.DibBytes);
        CollectionAssert.AreEqual(new byte[] { 1, 2 }, snapshot.PngBytes!.Value.ToArray());
    }

    [TestMethod]
    public void TimeoutOfFirstFormatStillAllowsRemainingFormatOfSameList()
    {
        using var peer = new ClipboardPeer();
        peer.Offer((CfUnicodeText, null), (CfDib, null));
        Assert.AreEqual(CfUnicodeText, peer.Sent(CbFormatDataRequest).Single().Word());
        peer.Tick(peer.RemoteStart + 30_000);
        peer.Data(Encoding.Unicode.GetBytes("late\0"));
        Assert.AreEqual(CfDib, peer.Sent(CbFormatDataRequest)[^1].Word());
        Assert.AreEqual(1, peer.Tick(peer.RemoteStart + 29_999));
        peer.Data([42]);
        peer.Drain();
        Assert.IsNull(peer.Snapshots.Single().Text);
        CollectionAssert.AreEqual(new byte[] { 42 }, peer.Snapshots.Single().DibBytes!.Value.ToArray());
    }

    [TestMethod]
    public void SupersededTextWithSameIdNeedsItsOwnReply()
    {
        using var peer = new ClipboardPeer();
        peer.Offer((CfUnicodeText, null));
        peer.Offer((CfUnicodeText, null));
        Assert.HasCount(1, peer.Sent(CbFormatDataRequest));
        peer.Data(Encoding.Unicode.GetBytes("old\0"));
        peer.Drain();
        Assert.IsEmpty(peer.Snapshots);
        Assert.HasCount(2, peer.Sent(CbFormatDataRequest));
        peer.Data(Encoding.Unicode.GetBytes("new\0"));
        peer.Data(Encoding.Unicode.GetBytes("duplicate\0"));
        peer.Drain();
        Assert.AreEqual("new", peer.Snapshots.Single().Text);
    }

    [TestMethod]
    public void LocalSelectionSupersedesThePendingRemoteSnapshot()
    {
        using var peer = new ClipboardPeer();
        peer.Offer((CfUnicodeText, null), (CfDib, null));
        Assert.IsTrue(peer.Clip.SetClipboard(new("host")));
        peer.Data(Encoding.Unicode.GetBytes("stale\0"));
        peer.Drain();
        Assert.IsEmpty(peer.Snapshots);
        Assert.HasCount(1, peer.Sent(CbFormatDataRequest));
        peer.Request(CfUnicodeText);
        Assert.AreEqual("host\0", Encoding.Unicode.GetString(peer.Sent(CbFormatDataResponse).Single().Body));
    }

    [TestMethod]
    public void ReconnectClearsQuarantineAndDiscardsTheOldQueue()
    {
        using var peer = new ClipboardPeer();
        Expire(peer);
        peer.Offer((CfDib, null));
        peer.Clip.OnDisconnected();
        peer.Connect();
        peer.Data([0xAA]);
        peer.Drain();
        Assert.IsTrue(peer.Clip.IsAvailable);
        Assert.IsEmpty(peer.Types);
        Assert.IsEmpty(peer.Snapshots);
        Assert.AreEqual(Timeout.Infinite, peer.Tick(ulong.MaxValue));
        peer.Offer((CfUnicodeText, null));
        Assert.AreEqual(CfUnicodeText, peer.Sent(CbFormatDataRequest).Single().Word());
        peer.Data(Encoding.Unicode.GetBytes("after\0"));
        peer.Drain();
        Assert.AreEqual("after", peer.Snapshots.Single().Text);
    }
}

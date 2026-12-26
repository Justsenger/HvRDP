using System.Buffers.Binary;
using System.Text;
using static HvRDP.Channels.CliprdrChannel;
using static HvRDP.HvRdpLimits;
using static HvRDP.Tests.ClipboardFiles.ClipboardPeer;

namespace HvRDP.Tests.ClipboardFiles;

[TestClass]
public sealed class StreamConcurrencyTests
{
    [TestMethod]
    public async Task ReentrantFileSubscriberCanReadOnlyAfterLockWasQueued()
    {
        using var peer = new ClipboardPeer();
        Task<byte[]>? read = null;
        bool publishedWhileSendingLock = false;
        peer.Clip.FilesReceived += list => read = peer.Clip.ReadRemoteFileRangeAsync(list.Epoch, 0, FiveGiB, 1);
        peer.OnSend = packet =>
        {
            if (packet.Type == CbLockClipData)
            {
                peer.Drain();
                publishedWhileSendingLock = peer.Files.Count != 0 || read is not null;
            }
        };
        peer.Remote(Entry("large", FiveGiB + 1));
        Assert.IsFalse(publishedWhileSendingLock);
        Assert.IsNotNull(read);
        CollectionAssert.AreEqual(new[] { CbFormatListResponse, CbFormatDataRequest, CbLockClipData, CbFileContentsRequest },
            peer.Types);
        var request = peer.Sent(CbFileContentsRequest).Single();
        Assert.AreEqual(peer.Sent(CbLockClipData).Single().Word(), request.Word(24));
        peer.Reply(request.Word(), [6]);
        CollectionAssert.AreEqual(new byte[] { 6 }, await read.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [TestMethod]
    public void ReplacementDuringLockSendRetiresUnpublishedLockExactlyOnce()
    {
        using var peer = new ClipboardPeer();
        peer.OnSend = packet =>
        {
            if (packet.Type == CbLockClipData)
                peer.Offer((CfUnicodeText, null));
        };
        peer.FileData(SerializeFileGroupDescriptorW([Entry("old")]));
        Assert.IsEmpty(peer.Files);
        Assert.AreEqual(peer.Sent(CbLockClipData).Single().Word(), peer.Sent(CbUnlockClipData).Single().Word());
        Assert.AreEqual(CfUnicodeText, peer.Sent(CbFormatDataRequest)[^1].Word());
        peer.Data(Encoding.Unicode.GetBytes("new\0"));
        peer.Drain();
        Assert.AreEqual("new", peer.Snapshots.Single().Text);
        Assert.HasCount(1, peer.Sent(CbUnlockClipData));
    }

    [TestMethod]
    public async Task DisconnectAfterOversizedChunkCompletesAllOutstandingTasks()
    {
        using var peer = new ClipboardPeer();
        uint epoch = peer.Remote();
        var read = peer.Clip.ReadRemoteFileRangeAsync(epoch, 0, 0, MaxFileChunkBytes);
        var size = peer.Clip.ReadRemoteFileSizeAsync(epoch, 0);
        uint stream = peer.Sent(CbFileContentsRequest)[0].Word();
        var error = Assert.ThrowsExactly<HvRdpProtocolException>(() => peer.Reply(stream, new byte[MaxFileChunkBytes + 1]));
        Assert.AreEqual(HvRdpErrorCode.QuotaExceeded, error.ErrorCode);
        peer.Clip.OnDisconnected();
        var first = await Throws<HvRdpProtocolException>(read).WaitAsync(TimeSpan.FromSeconds(5));
        var other = await Throws<HvRdpProtocolException>(size).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsTrue(first.ErrorCode is HvRdpErrorCode.Cancelled or HvRdpErrorCode.QuotaExceeded);
        Assert.AreEqual(HvRdpErrorCode.Cancelled, other.ErrorCode);
        Assert.IsFalse(peer.Clip.SupportsStreamingFiles);
    }

    [TestMethod]
    [DataRow("success")]
    [DataRow("cancel")]
    [DataRow("failure")]
    public async Task TwelveOutstandingRangesHoldTheListUntilTheLastReference(string lastOutcome)
    {
        using var peer = new ClipboardPeer();
        using var cancel = new CancellationTokenSource();
        uint epoch = peer.Remote(Entry("tree/", directory: true), Entry("tree/a", FiveGiB + 4096),
            Entry("tree/b", FiveGiB + 4096));
        uint lockId = peer.Sent(CbLockClipData).Single().Word();
        Assert.AreNotEqual(0u, lockId);
        const int last = 5;
        var reads = new Task<byte[]>[12];
        var starters = Enumerable.Range(0, 12).Select(i => Task.Run(() =>
        {
            reads[i] = peer.Clip.ReadRemoteFileRangeAsync(epoch, 1 + i % 2, FiveGiB + i * 16, 16,
                i == last ? cancel.Token : default);
        })).ToArray();
        await Task.WhenAll(starters).WaitAsync(TimeSpan.FromSeconds(5));
        var packets = peer.Sent(CbFileContentsRequest)
            .OrderBy(p => BinaryPrimitives.ReadInt64LittleEndian(p.Body[12..])).ToArray();
        Assert.HasCount(12, packets);
        Assert.AreEqual(12, packets.Select(p => p.Word()).Distinct().Count());
        Assert.HasCount(1, peer.Sent(CbLockClipData));
        for (int i = 0; i < 12; ++i)
        {
            Assert.IsFalse(reads[i].IsCompleted);
            Assert.AreEqual((uint)(1 + i % 2), packets[i].Word(4));
            Assert.AreEqual(FiveGiB + i * 16, BinaryPrimitives.ReadInt64LittleEndian(packets[i].Body[12..]));
            Assert.AreEqual(lockId, packets[i].Word(24));
        }

        peer.Clear();
        for (int i = 0; i < 32; ++i)
            Assert.IsTrue(peer.Clip.SetClipboard(new($"copy-{i}")));
        Assert.IsEmpty(peer.Types);
        var others = Enumerable.Range(0, 12).Where(i => i != last).Reverse().ToArray();
        var responders = others.Select(i => Task.Run(() => peer.Reply(packets[i].Word(), [(byte)i]))).ToArray();
        await Task.WhenAll(responders).WaitAsync(TimeSpan.FromSeconds(5));
        foreach (int i in others)
            CollectionAssert.AreEqual(new byte[] { (byte)i }, await reads[i].WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.IsFalse(reads[last].IsCompleted);
        Assert.IsEmpty(peer.Types);

        switch (lastOutcome)
        {
            case "success":
                peer.Reply(packets[last].Word(), [last]);
                CollectionAssert.AreEqual(new byte[] { last }, await reads[last].WaitAsync(TimeSpan.FromSeconds(5)));
                break;
            case "cancel":
                cancel.Cancel();
                await Throws<OperationCanceledException>(reads[last]).WaitAsync(TimeSpan.FromSeconds(5));
                break;
            case "failure":
                peer.Reply(packets[last].Word(), [], CbResponseFail);
                var error = await Throws<HvRdpProtocolException>(reads[last]).WaitAsync(TimeSpan.FromSeconds(5));
                Assert.AreEqual(HvRdpErrorCode.ProtocolViolation, error.ErrorCode);
                break;
            default:
                Assert.Fail(lastOutcome);
                break;
        }

        peer.Reply(packets[last].Word(), [88]);
        CollectionAssert.AreEqual(new[] { CbUnlockClipData, CbFormatList }, peer.Types);
        Assert.AreEqual(lockId, peer.Sent(CbUnlockClipData).Single().Word());
        CollectionAssert.AreEqual(LongList((CfUnicodeText, null)), peer.Sent(CbFormatList).Single().Body.ToArray());
        peer.Request(CfUnicodeText);
        Assert.AreEqual("copy-31\0", Encoding.Unicode.GetString(peer.Sent(CbFormatDataResponse).Single().Body));
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task AllStreamsCompletingTogetherPublishJustOneDeferredFileList(bool locked)
    {
        using var peer = new ClipboardPeer(locked ? Full : Full & ~CbCanLockClipData);
        uint epoch = peer.Remote();
        var tasks = Enumerable.Range(0, 12)
            .Select(i => peer.Clip.ReadRemoteFileRangeAsync(epoch, 0, i, 1)).ToArray();
        var packets = peer.Sent(CbFileContentsRequest);
        Assert.HasCount(12, packets);
        Assert.IsTrue(packets.All(p => p.Body.Length == (locked ? 28 : 24)));
        peer.Clear();
        var fileAck = peer.Announce("after.bin");
        Assert.IsEmpty(peer.Types);
        Assert.IsFalse(peer.Clip.PasteCurrentFiles());
        var replies = packets.Select((packet, i) => Task.Run(() => peer.Reply(packet.Word(), [(byte)i]))).ToArray();
        await Task.WhenAll(replies).WaitAsync(TimeSpan.FromSeconds(5));
        var chunks = await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(5));
        for (int i = 0; i < chunks.Length; i++)
            CollectionAssert.AreEqual(new byte[] { (byte)i }, chunks[i]);
        ushort[] expected = locked ? [CbUnlockClipData, CbFormatList] : [CbFormatList];
        CollectionAssert.AreEqual(expected, peer.Types);
        if (locked)
            Assert.AreEqual(packets[0].Word(24), peer.Sent(CbUnlockClipData).Single().Word());
        Assert.IsFalse(fileAck.IsCompleted);
        peer.Ack();
        Assert.IsTrue(await fileAck.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.IsTrue(peer.Clip.PasteCurrentFiles());
    }

    [TestMethod]
    public async Task ConcurrentLimitReturnsCapacityAfterOneCancellation()
    {
        using var peer = new ClipboardPeer();
        using var cancel = new CancellationTokenSource();
        uint epoch = peer.Remote();
        var reads = Enumerable.Range(0, MaxConcurrentFileStreams)
            .Select(i => peer.Clip.ReadRemoteFileRangeAsync(epoch, 0, i, 1, i == 0 ? cancel.Token : default))
            .ToArray();
        var requests = peer.Sent(CbFileContentsRequest);
        Assert.HasCount(MaxConcurrentFileStreams, requests);
        var excess = peer.Clip.ReadRemoteFileSizeAsync(epoch, 0);
        var error = await Throws<HvRdpProtocolException>(excess).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(HvRdpErrorCode.QuotaExceeded, error.ErrorCode);
        Assert.HasCount(MaxConcurrentFileStreams, peer.Sent(CbFileContentsRequest));
        cancel.Cancel();
        await Throws<OperationCanceledException>(reads[0]).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsEmpty(peer.Sent(CbUnlockClipData));
        var size = peer.Clip.ReadRemoteFileSizeAsync(epoch, 0);
        var replacement = peer.Sent(CbFileContentsRequest)[^1];
        Assert.AreEqual(FileContentsSize, replacement.Word(8));
        Assert.IsFalse(requests.Any(p => p.Word() == replacement.Word()));
        peer.Reply(requests[0].Word(), [77]);
        Assert.IsFalse(size.IsCompleted);
        peer.Reply(replacement.Word(), BitConverter.GetBytes(FiveGiB));
        Assert.AreEqual(FiveGiB, await size.WaitAsync(TimeSpan.FromSeconds(5)));
        for (int i = requests.Length - 1; i >= 1; --i)
            peer.Reply(requests[i].Word(), [(byte)i]);
        byte[][] result = await Task.WhenAll(reads[1..]).WaitAsync(TimeSpan.FromSeconds(5));
        for (int i = 0; i < result.Length; ++i)
            Assert.AreEqual((byte)(i + 1), result[i].Single());
        peer.Offer();
        Assert.AreEqual(requests[0].Word(24), peer.Sent(CbUnlockClipData).Single().Word());
    }

    [TestMethod]
    public async Task TwoRetiredEpochsUnlockIndependentlyInReverseOrder()
    {
        using var peer = new ClipboardPeer();
        uint a = peer.Remote(Entry("a"));
        var first = peer.Clip.ReadRemoteFileRangeAsync(a, 0, 0, 1);
        uint b = peer.Remote(Entry("b"));
        var second = peer.Clip.ReadRemoteFileSizeAsync(b, 0);
        var requests = peer.Sent(CbFileContentsRequest);
        uint lockA = requests[0].Word(24);
        uint lockB = requests[1].Word(24);
        Assert.AreNotEqual(lockA, lockB);
        Assert.IsEmpty(peer.Sent(CbUnlockClipData));
        peer.Clear();
        Assert.IsTrue(peer.Clip.SetClipboard(new("latest")));
        Assert.IsEmpty(peer.Types);
        peer.Reply(requests[1].Word(), BitConverter.GetBytes(50L));
        Assert.AreEqual(50L, await second.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.AreEqual(lockB, peer.Sent(CbUnlockClipData).Single().Word());
        Assert.IsEmpty(peer.Sent(CbFormatList));
        peer.Reply(requests[0].Word(), [90]);
        CollectionAssert.AreEqual(new byte[] { 90 }, await first.WaitAsync(TimeSpan.FromSeconds(5)));
        CollectionAssert.AreEqual(new[] { CbUnlockClipData, CbUnlockClipData, CbFormatList }, peer.Types);
        Assert.AreEqual(lockA, peer.Sent(CbUnlockClipData)[1].Word());
    }

    [TestMethod]
    public async Task UnlockedSelectionChangeCancelsOldRangesAndIgnoresLateReplies()
    {
        using var peer = new ClipboardPeer(Full & ~CbCanLockClipData);
        uint epoch = peer.Remote(Entry("old"));
        var old = peer.Clip.ReadRemoteFileRangeAsync(epoch, 0, 0, 1);
        uint next = peer.Remote(Entry("next"));
        var error = await Throws<HvRdpProtocolException>(old).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(HvRdpErrorCode.Cancelled, error.ErrorCode);
        var current = peer.Clip.ReadRemoteFileRangeAsync(next, 0, 0, 1);
        var requests = peer.Sent(CbFileContentsRequest);
        peer.Reply(requests[0].Word(), [99]);
        Assert.IsFalse(current.IsCompleted);
        peer.Reply(requests[1].Word(), [22]);
        CollectionAssert.AreEqual(new byte[] { 22 }, await current.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.IsEmpty(peer.Sent(CbLockClipData));
        Assert.IsEmpty(peer.Sent(CbUnlockClipData));
    }

    [TestMethod]
    public async Task DisconnectResolvesAllReadsAndQueuedFileAckWithoutSendingDeferredList()
    {
        using var peer = new ClipboardPeer();
        uint epoch = peer.Remote();
        var pending = Enumerable.Range(0, 12)
            .Select(i => peer.Clip.ReadRemoteFileRangeAsync(epoch, 0, i, 1)).ToArray();
        var requests = peer.Sent(CbFileContentsRequest);
        Assert.HasCount(12, requests);
        peer.Clear();
        var ack = peer.Announce();
        peer.Clip.OnDisconnected();
        Assert.IsFalse(await ack.WaitAsync(TimeSpan.FromSeconds(5)));
        foreach (var task in pending)
        {
            var error = await Throws<HvRdpProtocolException>(task).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.AreEqual(HvRdpErrorCode.Cancelled, error.ErrorCode);
        }
        Assert.IsEmpty(peer.Types);
        peer.Connect();
        uint next = peer.Remote();
        var read = peer.Clip.ReadRemoteFileRangeAsync(next, 0, 0, 1);
        foreach (var old in requests)
            peer.Reply(old.Word(), [90]);
        Assert.IsFalse(read.IsCompleted);
        peer.Reply(peer.Sent(CbFileContentsRequest).Single().Word(), [25]);
        CollectionAssert.AreEqual(new byte[] { 25 }, await read.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.IsEmpty(peer.Sent(CbUnlockClipData));
    }

    [TestMethod]
    public async Task SynchronousSendFailureRollsBackPinAndPendingStream()
    {
        using var peer = new ClipboardPeer();
        uint epoch = peer.Remote();
        uint lockId = peer.Sent(CbLockClipData).Single().Word();
        peer.OnSend = packet =>
        {
            if (packet.Type == CbFileContentsRequest)
                throw new IOException("Simulated queue failure");
        };
        var pending = peer.Clip.ReadRemoteFileRangeAsync(epoch, 0, 0, 1);
        await Throws<IOException>(pending).WaitAsync(TimeSpan.FromSeconds(5));
        peer.OnSend = null;
        peer.Clear();
        Assert.IsTrue(peer.Clip.SetClipboard(new("next")));
        CollectionAssert.AreEqual(new[] { CbUnlockClipData, CbFormatList }, peer.Types);
        Assert.AreEqual(lockId, peer.Sent(CbUnlockClipData).Single().Word());
    }
}

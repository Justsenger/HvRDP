using static HvRDP.Channels.CliprdrChannel;
using static HvRDP.HvRdpLimits;
using static HvRDP.Tests.ClipboardFiles.ClipboardPeer;

namespace HvRDP.Tests.ClipboardFiles;

[TestClass]
public sealed class LocalFileTests
{
    [TestMethod]
    [DataRow(0UL, 0u)]
    [DataRow(0xFFFFFFFFUL, 2u)]
    [DataRow(0x100000000UL, 1u)]
    [DataRow(5368709120UL, 32u)]
    [DataRow(0x12345678ABCDEF01UL, 7u)]
    [DataRow(0x7FFFFFFFFFFFFFFEUL, 1u)]
    [DataRow(1UL, (uint)MaxFileChunkBytes)]
    public async Task LocalCallbackReceivesFullPositionAndOriginalIndex(ulong offset, uint requested)
    {
        using var peer = new ClipboardPeer();
        (int Index, bool Size, long Offset, int Count)? observed = null;
        byte[] bytes = requested == 0 ? [] : [21];
        await peer.PublishAsync((index, size, pos, count, _) =>
        {
            observed = (index, size, pos, count);
            return Task.FromResult<byte[]?>(bytes);
        }, Entry("tree", directory: true), Entry("tree/data", long.MaxValue)).WaitAsync(TimeSpan.FromSeconds(5));
        peer.ReadLocal(0xFE123456, offset: offset, count: requested, index: 1);
        Assert.AreEqual((1, false, (long)offset, (int)requested), observed);
        peer.CheckReply(0xFE123456, CbResponseOk, bytes);
    }

    [TestMethod]
    [DataRow("throw")]
    [DataRow("fault")]
    [DataRow("cancel")]
    [DataRow("null")]
    [DataRow("range-overrun")]
    [DataRow("size-short")]
    [DataRow("size-long")]
    public async Task InvalidCallbackOutcomeReturnsOnlyFailedStreamIdAndLeavesReaderUsable(string outcome)
    {
        using var peer = new ClipboardPeer();
        int calls = 0;
        await peer.PublishAsync((_, _, _, _, _) =>
        {
            if (++calls > 1)
                return Task.FromResult<byte[]?>([75]);
            return outcome switch
            {
                "throw" => throw new IOException("synchronous read"),
                "fault" => Task.FromException<byte[]?>(new IOException("faulted read")),
                "cancel" => Task.FromCanceled<byte[]?>(new CancellationToken(true)),
                "null" => Task.FromResult<byte[]?>(null),
                "range-overrun" => Task.FromResult<byte[]?>([1, 2]),
                "size-short" => Task.FromResult<byte[]?>(new byte[7]),
                "size-long" => Task.FromResult<byte[]?>(new byte[9]),
                _ => throw new ArgumentException(outcome)
            };
        }).WaitAsync(TimeSpan.FromSeconds(5));
        bool size = outcome.StartsWith("size-", StringComparison.Ordinal);
        peer.ReadLocal(101, size ? FileContentsSize : FileContentsRange, count: size ? 8u : 1u);
        Assert.AreEqual(1, calls);
        peer.CheckReply(101, CbResponseFail);
        peer.ReadLocal(102);
        peer.CheckReply(102, CbResponseOk, 75);
        Assert.AreEqual(2, calls);
    }

    [TestMethod]
    [DataRow(0u, 0UL, 1u, 0u)]
    [DataRow(FileContentsRange | FileContentsSize, 0UL, 8u, 0u)]
    [DataRow(FileContentsSize, 1UL, 8u, 0u)]
    [DataRow(FileContentsSize, 0UL, 7u, 0u)]
    [DataRow(FileContentsSize, 0UL, 9u, 0u)]
    [DataRow(FileContentsRange, 0x8000000000000000UL, 1u, 0u)]
    [DataRow(FileContentsRange, ulong.MaxValue, 1u, 0u)]
    [DataRow(FileContentsRange, 0UL, (uint)MaxFileChunkBytes + 1u, 0u)]
    [DataRow(FileContentsRange, 0UL, 1u, 1u)]
    [DataRow(FileContentsRange, 0UL, 1u, 2u)]
    [DataRow(FileContentsRange, 0UL, 1u, uint.MaxValue)]
    public async Task InvalidRequestDoesNotInvokeLocalReader(uint kind, ulong offset, uint count, uint index)
    {
        using var peer = new ClipboardPeer();
        int calls = 0;
        await peer.PublishAsync((_, _, _, _, _) =>
        {
            calls++;
            return Task.FromResult<byte[]?>([1]);
        }, Entry("file"), Entry("dir", directory: true)).WaitAsync(TimeSpan.FromSeconds(5));
        peer.ReadLocal(87, kind, offset, count, index);
        Assert.AreEqual(0, calls);
        peer.CheckReply(87, CbResponseFail);
    }

    [TestMethod]
    public async Task SizeCallbackReturnsEightBytesUnmodified()
    {
        using var peer = new ClipboardPeer();
        byte[] size = BitConverter.GetBytes(FiveGiB + 215);
        (bool Query, long Offset, int Count)? observed = null;
        await peer.PublishAsync((_, query, position, count, _) =>
        {
            observed = (query, position, count);
            return Task.FromResult<byte[]?>(size);
        }).WaitAsync(TimeSpan.FromSeconds(5));
        peer.ReadLocal(49, FileContentsSize, count: 8);
        Assert.AreEqual((true, 0L, 8), observed);
        peer.CheckReply(49, CbResponseOk, size);
    }

    [TestMethod]
    public async Task OnlySixteenDistinctLocalLocksAreRetainedAndFreedSlotsCanBeReused()
    {
        using var peer = new ClipboardPeer();
        await peer.PublishAsync((_, _, _, _, _) => Task.FromResult<byte[]?>([31])).WaitAsync(TimeSpan.FromSeconds(5));
        peer.Control(CbLockClipData, 1);
        for (uint id = 1; id <= 17; ++id)
            peer.Control(CbLockClipData, id);
        for (uint id = 1; id <= 16; ++id)
        {
            peer.ReadLocal(id, lockId: id);
            peer.CheckReply(id, CbResponseOk, 31);
        }
        peer.ReadLocal(17, lockId: 17);
        peer.CheckReply(17, CbResponseFail);
        peer.Control(CbUnlockClipData, 8);
        peer.Control(CbUnlockClipData, 8);
        peer.Control(CbLockClipData, 17);
        peer.Control(CbLockClipData, 18);
        peer.ReadLocal(81, lockId: 8);
        peer.CheckReply(81, CbResponseFail);
        peer.ReadLocal(82, lockId: 17);
        peer.CheckReply(82, CbResponseOk, 31);
        peer.ReadLocal(83, lockId: 18);
        peer.CheckReply(83, CbResponseFail);
    }

    [TestMethod]
    public async Task DuplicateLockCannotRebindOldIdToReplacementFiles()
    {
        using var peer = new ClipboardPeer();
        await peer.PublishAsync((_, _, _, _, _) => Task.FromResult<byte[]?>([1]), Entry("a"))
            .WaitAsync(TimeSpan.FromSeconds(5));
        peer.Control(CbLockClipData, 27);
        await peer.PublishAsync((_, _, _, _, _) => Task.FromResult<byte[]?>([2]), Entry("b"))
            .WaitAsync(TimeSpan.FromSeconds(5));
        peer.Control(CbLockClipData, 27);
        peer.ReadLocal(1, lockId: 27);
        peer.ReadLocal(2);
        peer.CheckReply(1, CbResponseOk, 1);
        peer.CheckReply(2, CbResponseOk, 2);
        peer.Control(CbUnlockClipData, 27);
        peer.ReadLocal(3, lockId: 27);
        peer.CheckReply(3, CbResponseFail);
        peer.Control(CbLockClipData, 27);
        peer.ReadLocal(4, lockId: 27);
        peer.CheckReply(4, CbResponseOk, 2);
    }

    [TestMethod]
    public async Task LockWithoutNegotiationDoesNotRetainRevokedFiles()
    {
        using var peer = new ClipboardPeer(Full & ~CbCanLockClipData);
        await peer.PublishAsync((_, _, _, _, _) => Task.FromResult<byte[]?>([5])).WaitAsync(TimeSpan.FromSeconds(5));
        peer.Control(CbLockClipData, 7);
        peer.Clip.RevokeFiles();
        peer.ReadLocal(9, lockId: 7);
        peer.CheckReply(9, CbResponseFail);
    }

    [TestMethod]
    [DataRow("revoked")]
    [DataRow("locked")]
    [DataRow("unlocked")]
    [DataRow("cancelled")]
    [DataRow("faulted")]
    public async Task CallbackCompletionRechecksSelectionAndLockLifetime(string mode)
    {
        using var peer = new ClipboardPeer();
        var gate = new TaskCompletionSource<byte[]?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var sent = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        await peer.PublishAsync((_, _, _, _, _) => gate.Task.WaitAsync(TimeSpan.FromSeconds(5)))
            .WaitAsync(TimeSpan.FromSeconds(5));
        peer.OnSend = packet =>
        {
            if (packet.Type == CbFileContentsResponse)
                sent.TrySetResult(true);
        };
        bool locked = mode is "locked" or "unlocked";
        if (locked)
            peer.Control(CbLockClipData, 70);
        peer.ReadLocal(9, lockId: locked ? 70u : null);
        Assert.IsEmpty(peer.Sent(CbFileContentsResponse));
        if (mode is "revoked" or "locked")
            peer.Clip.RevokeFiles();
        if (mode == "unlocked")
            peer.Control(CbUnlockClipData, 70);
        if (mode == "cancelled")
            gate.SetCanceled();
        else if (mode == "faulted")
            gate.SetException(new IOException("failed during callback"));
        else
            gate.SetResult([93]);
        await sent.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (mode == "locked")
            peer.CheckReply(9, CbResponseOk, 93);
        else
            peer.CheckReply(9, CbResponseFail);
    }

    [TestMethod]
    public async Task DisconnectInsideCallbackDropsOldResponseAndForgetsLocks()
    {
        using var peer = new ClipboardPeer();
        int calls = 0;
        await peer.PublishAsync((_, _, _, _, _) =>
        {
            calls++;
            peer.Clip.OnDisconnected();
            peer.Connect();
            return Task.FromResult<byte[]?>([73]);
        }).WaitAsync(TimeSpan.FromSeconds(5));
        peer.Control(CbLockClipData, 71);
        peer.ReadLocal(5, lockId: 71);
        Assert.AreEqual(1, calls);
        Assert.IsEmpty(peer.Sent(CbFileContentsResponse));
        Assert.IsFalse(peer.Clip.PasteCurrentFiles());
        peer.ReadLocal(6, lockId: 71);
        peer.CheckReply(6, CbResponseFail);
        Assert.AreEqual(1, calls);
    }

    [TestMethod]
    public async Task FullLocalReaderPoolRejectsExcessThenRecoversAfterDrain()
    {
        using var peer = new ClipboardPeer();
        var hold = new TaskCompletionSource<byte[]?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var drained = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        int completed = 0;
        await peer.PublishAsync((_, _, _, _, _) =>
        {
            Interlocked.Increment(ref calls);
            return hold.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }).WaitAsync(TimeSpan.FromSeconds(5));
        peer.OnSend = p =>
        {
            if (p.Type == CbFileContentsResponse && p.Flags == CbResponseOk &&
                Interlocked.Increment(ref completed) == MaxConcurrentFileStreams)
                drained.TrySetResult(true);
        };
        for (uint i = 1; i <= MaxConcurrentFileStreams; i++)
            peer.ReadLocal(i);
        Assert.IsEmpty(peer.Types);
        peer.ReadLocal(501);
        peer.CheckReply(501, CbResponseFail);
        Assert.AreEqual(MaxConcurrentFileStreams, calls);
        hold.SetResult([38]);
        await drained.Task.WaitAsync(TimeSpan.FromSeconds(5));
        for (uint i = 1; i <= MaxConcurrentFileStreams; i++)
            peer.CheckReply(i, CbResponseOk, 38);
        peer.ReadLocal(502);
        peer.CheckReply(502, CbResponseOk, 38);
        Assert.AreEqual(MaxConcurrentFileStreams + 1, calls);
    }
}

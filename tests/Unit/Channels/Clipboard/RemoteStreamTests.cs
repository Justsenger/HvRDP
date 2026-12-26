using System.Buffers.Binary;
using static HvRDP.Channels.CliprdrChannel;
using static HvRDP.HvRdpLimits;
using static HvRDP.Tests.ClipboardFiles.ClipboardPeer;

namespace HvRDP.Tests.ClipboardFiles;

[TestClass]
public sealed class RemoteStreamTests
{
    [TestMethod]
    [DataRow(0L, 0)]
    [DataRow(2147483647L, 2)]
    [DataRow(2147483648L, 1)]
    [DataRow(4294967295L, 2)]
    [DataRow(4294967296L, 1)]
    [DataRow(FiveGiB, 17)]
    [DataRow(0x12345678ABCDEF01L, 3)]
    [DataRow(long.MaxValue - 1, 1)]
    [DataRow(FiveGiB + 1, MaxFileChunkBytes)]
    public async Task RangeEncodesBothWordsAndPreservesPayload(long offset, int count)
    {
        using var peer = new ClipboardPeer();
        uint epoch = peer.Remote(Entry("big", long.MaxValue));
        var pending = peer.Clip.ReadRemoteFileRangeAsync(epoch, 0, offset, count);
        var request = peer.Sent(CbFileContentsRequest).Single();
        Assert.AreEqual(28, request.Body.Length);
        Assert.AreNotEqual(0u, request.Word());
        Assert.AreEqual(0u, request.Word(4));
        Assert.AreEqual(FileContentsRange, request.Word(8));
        Assert.AreEqual((uint)offset, request.Word(12));
        Assert.AreEqual((uint)(offset >> 32), request.Word(16));
        Assert.AreEqual((uint)count, request.Word(20));
        Assert.AreEqual(peer.Sent(CbLockClipData).Single().Word(), request.Word(24));
        byte[] payload = new byte[count];
        if (count != 0)
        {
            payload[0] = 0xA5;
            payload[^1] = 0x5A;
        }
        peer.Reply(request.Word(), payload);
        var received = await pending.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsTrue(payload.AsSpan().SequenceEqual(received));
        Assert.IsEmpty(peer.Sent(CbUnlockClipData));
    }

    [TestMethod]
    [DataRow(-1L, 1, "offset")]
    [DataRow(long.MinValue, 0, "offset")]
    [DataRow(0L, -1, "count")]
    [DataRow(1L, MaxFileChunkBytes + 1, "count")]
    [DataRow(0L, int.MaxValue, "count")]
    public void OutOfBoundsRangeIsRejectedBeforeIssuingAStream(long offset, int count, string parameter)
    {
        using var peer = new ClipboardPeer();
        uint epoch = peer.Remote();
        var error = Assert.ThrowsExactly<ArgumentOutOfRangeException>(() =>
        {
            _ = peer.Clip.ReadRemoteFileRangeAsync(epoch, 0, offset, count);
        });
        Assert.AreEqual(parameter, error.ParamName);
        Assert.IsEmpty(peer.Sent(CbFileContentsRequest));
    }

    [TestMethod]
    [DataRow(long.MaxValue, 2)]
    [DataRow(long.MaxValue - 2, 4)]
    [DataRow(long.MaxValue - MaxFileChunkBytes + 2, MaxFileChunkBytes)]
    public async Task RangeCannotReturnBytesBeyondInt64Positions(long offset, int count)
    {
        using var peer = new ClipboardPeer();
        uint epoch = peer.Remote();
        try
        {
            var task = peer.Clip.ReadRemoteFileRangeAsync(epoch, 0, offset, count);
            if (peer.Sent(CbFileContentsRequest).SingleOrDefault() is { } request)
                peer.Reply(request.Word(), new byte[count]);
            byte[] result = await task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.IsTrue(result.Length == 0 || result.Length - 1L <= long.MaxValue - offset,
                $"Range at {offset} returned {result.Length} bytes past the representable position.");
        }
        catch (ArgumentOutOfRangeException ex)
        {
            Assert.IsTrue(ex.ParamName is "offset" or "count");
        }
        catch (HvRdpProtocolException ex)
        {
            Assert.IsTrue(ex.ErrorCode is HvRdpErrorCode.QuotaExceeded or HvRdpErrorCode.ProtocolViolation);
        }
    }

    [TestMethod]
    [DataRow(2147483647L, true)]
    [DataRow(2147483648L, false)]
    [DataRow(FiveGiB, false)]
    public async Task NoHugeFileCapabilityEnforcesSignedOffsetLimit(long offset, bool allowed)
    {
        using var peer = new ClipboardPeer(Full & ~CbHugeFileSupportEnabled);
        uint epoch = peer.Remote(Entry("big", FiveGiB + 1));
        var pending = peer.Clip.ReadRemoteFileRangeAsync(epoch, 0, offset, 1);
        if (allowed)
        {
            var packet = peer.Sent(CbFileContentsRequest).Single();
            Assert.AreEqual(offset, BinaryPrimitives.ReadInt64LittleEndian(packet.Body[12..]));
            peer.Reply(packet.Word(), [21]);
            CollectionAssert.AreEqual(new byte[] { 21 }, await pending.WaitAsync(TimeSpan.FromSeconds(5)));
        }
        else
        {
            var error = await Throws<HvRdpProtocolException>(pending).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.AreEqual(HvRdpErrorCode.ChannelError, error.ErrorCode);
            Assert.IsEmpty(peer.Sent(CbFileContentsRequest));
        }
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(1)]
    [DataRow(4)]
    [DataRow(7)]
    [DataRow(9)]
    [DataRow(16)]
    public async Task SizeRequiresExactlyEightBytesAndReleasesTheStream(int actual)
    {
        using var peer = new ClipboardPeer();
        uint epoch = peer.Remote();
        var pending = peer.Clip.ReadRemoteFileSizeAsync(epoch, 0);
        var request = peer.Sent(CbFileContentsRequest).Single();
        Assert.AreEqual(FileContentsSize, request.Word(8));
        Assert.AreEqual(0L, BinaryPrimitives.ReadInt64LittleEndian(request.Body[12..]));
        Assert.AreEqual(8u, request.Word(20));
        Assert.IsTrue(peer.Clip.SetClipboard(new("wait")));
        peer.Reply(request.Word(), new byte[actual]);
        var error = await Throws<HvRdpProtocolException>(pending).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(HvRdpErrorCode.ProtocolViolation, error.ErrorCode);
        Assert.AreEqual(request.Word(24), peer.Sent(CbUnlockClipData).Single().Word());
        Assert.HasCount(1, peer.Sent(CbFormatList));
    }

    [TestMethod]
    [DataRow(0L)]
    [DataRow(4294967296L)]
    [DataRow(FiveGiB + 9)]
    [DataRow(long.MaxValue)]
    public async Task SizeCanResolveAnUnknownDescriptorLength(long length)
    {
        using var peer = new ClipboardPeer();
        uint epoch = peer.Remote();
        var read = peer.Clip.ReadRemoteFileSizeAsync(epoch, 0);
        peer.Reply(peer.Sent(CbFileContentsRequest).Single().Word(), BitConverter.GetBytes(length));
        Assert.AreEqual(length, await read.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [TestMethod]
    [DataRow(0L, 1L)]
    [DataRow(4294967295L, 4294967296L)]
    [DataRow(FiveGiB, FiveGiB + 1)]
    public async Task SizeMayNotExceedKnownDescriptorLength(long declared, long reported)
    {
        using var peer = new ClipboardPeer();
        uint epoch = peer.Remote(Entry("fixed", declared));
        Assert.AreEqual(declared, peer.Files.Single().Entries.Single().FileSize);
        var pending = peer.Clip.ReadRemoteFileSizeAsync(epoch, 0);
        peer.Reply(peer.Sent(CbFileContentsRequest).Single().Word(), BitConverter.GetBytes(reported));
        var error = await Throws<HvRdpProtocolException>(pending).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsTrue(error.ErrorCode is HvRdpErrorCode.ProtocolViolation or HvRdpErrorCode.QuotaExceeded);
    }

    [TestMethod]
    [DataRow(0x8000000000000000UL)]
    [DataRow(ulong.MaxValue)]
    public async Task UnsignedSizeCannotWrapToNegative(ulong size)
    {
        using var peer = new ClipboardPeer();
        uint epoch = peer.Remote();
        var task = peer.Clip.ReadRemoteFileSizeAsync(epoch, 0);
        peer.Reply(peer.Sent(CbFileContentsRequest).Single().Word(), BitConverter.GetBytes(size));
        var error = await Throws<HvRdpProtocolException>(task).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(HvRdpErrorCode.QuotaExceeded, error.ErrorCode);
    }

    [TestMethod]
    [DataRow(0, 1)]
    [DataRow(1, 2)]
    [DataRow(MaxFileChunkBytes - 1, MaxFileChunkBytes)]
    public async Task RangeLargerThanRequestedFailsOnlyItsOwnStream(int requested, int actual)
    {
        using var peer = new ClipboardPeer();
        uint epoch = peer.Remote();
        var bad = peer.Clip.ReadRemoteFileRangeAsync(epoch, 0, 0, requested);
        var good = peer.Clip.ReadRemoteFileRangeAsync(epoch, 0, FiveGiB, 2);
        var packets = peer.Sent(CbFileContentsRequest);
        peer.Reply(packets[0].Word(), new byte[actual]);
        var error = await Throws<HvRdpProtocolException>(bad).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(HvRdpErrorCode.ProtocolViolation, error.ErrorCode);
        Assert.IsFalse(good.IsCompleted);
        peer.Reply(packets[1].Word(), [15]);
        CollectionAssert.AreEqual(new byte[] { 15 }, await good.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [TestMethod]
    [DataRow(0u, CbResponseOk)]
    [DataRow(uint.MaxValue, CbResponseFail)]
    public async Task UnknownStreamCannotDrainTheLastReference(uint unknown, ushort status)
    {
        using var peer = new ClipboardPeer();
        uint epoch = peer.Remote();
        var task = peer.Clip.ReadRemoteFileRangeAsync(epoch, 0, 0, 1);
        var request = peer.Sent(CbFileContentsRequest).Single();
        Assert.AreNotEqual(unknown, request.Word());
        Assert.IsTrue(peer.Clip.SetClipboard(new("pending")));
        peer.Clear();
        peer.Reply(unknown, [9], status);
        Assert.IsFalse(task.IsCompleted);
        Assert.IsEmpty(peer.Types);
        peer.Reply(request.Word(), [8]);
        peer.Reply(request.Word(), [7]);
        CollectionAssert.AreEqual(new byte[] { 8 }, await task.WaitAsync(TimeSpan.FromSeconds(5)));
        CollectionAssert.AreEqual(new[] { CbUnlockClipData, CbFormatList }, peer.Types);
        Assert.AreEqual(request.Word(24), peer.Sent(CbUnlockClipData).Single().Word());
    }

    [TestMethod]
    [DataRow(-1)]
    [DataRow(0)]
    [DataRow(2)]
    public async Task DirectoryAndOutOfRangeIndicesDoNotConsumeStreamIds(int index)
    {
        using var peer = new ClipboardPeer();
        uint epoch = peer.Remote(Entry("folder", directory: true), Entry("folder/item"));
        var task = peer.Clip.ReadRemoteFileRangeAsync(epoch, index, 0, 1);
        var error = await Throws<ArgumentOutOfRangeException>(task).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual("fileIndex", error.ParamName);
        Assert.IsEmpty(peer.Sent(CbFileContentsRequest));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ZeroOrSupersededEpochCannotReadNewSelection(bool zero)
    {
        using var peer = new ClipboardPeer();
        uint old = peer.Remote(Entry("old"));
        Assert.AreNotEqual(old, peer.Remote(Entry("new")));
        var task = peer.Clip.ReadRemoteFileSizeAsync(zero ? 0 : old, 0);
        var error = await Throws<HvRdpProtocolException>(task).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(HvRdpErrorCode.ChannelError, error.ErrorCode);
        Assert.IsEmpty(peer.Sent(CbFileContentsRequest));
    }
}

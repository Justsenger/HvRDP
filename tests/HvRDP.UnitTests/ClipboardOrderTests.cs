using System.Buffers.Binary;
using HvRDP.Channels;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static HvRDP.Channels.CliprdrChannel;

namespace HvRDP.UnitTests;

public sealed partial class M4ChannelsAndSecurityTests
{
    private static CliprdrChannel OpenClipboard(StaticChannelMux mux, uint flags)
    {
        var clip = new CliprdrChannel(mux, () => { }, () => true, true);
        mux.Register(clip);
        mux.BindServerChannelIds([1004]);
        clip.OnDataReceived(BuildServerClipCaps(flags));
        clip.OnDataReceived(BuildPacket(CbMonitorReady, 0, []));
        return clip;
    }

    private static Task<bool> Publish(CliprdrChannel clip, string file, CancellationToken token = default)
        => clip.AnnounceFilesAsync([new(file, false, 1, null, 0)],
            (_, _, _, _, _) => Task.FromResult<byte[]?>([1]), token);

    [TestMethod]
    public async Task ExpiredOrCancelledFileAnnouncementCannotAuthorizePaste()
    {
        List<byte[]> sent = [];
        var clip = OpenClipboard(CreateCapturingStaticMux("cliprdr", sent, out _), 0x1e);
        Task<bool> first = Publish(clip, "a");
        ulong now = (ulong)Environment.TickCount64;
        clip.CheckTimeoutsAndGetWaitMs(now + ListAckTimeoutMs);
        Assert.IsFalse(await first.WaitAsync(TimeSpan.FromSeconds(2)));
        byte[] ack = BuildPacket(CbFormatListResponse, CbResponseOk, []);
        clip.OnDataReceived(ack);
        Assert.IsFalse(clip.PasteCurrentFiles());

        Task<bool> replaced = Publish(clip, "b");
        Task<bool> queued = Publish(clip, "c");
        Assert.IsFalse(await replaced);
        int before = sent.Count;
        clip.CheckTimeoutsAndGetWaitMs((ulong)Environment.TickCount64 + ListAckTimeoutMs + 1);
        Assert.AreEqual(before, sent.Count);
        clip.OnDataReceived(ack);
        Assert.AreEqual(before + 1, sent.Count);
        Assert.IsFalse(queued.IsCompleted);
        Assert.IsFalse(clip.PasteCurrentFiles());
        clip.OnDataReceived(BuildPacket(CbFormatListResponse, CbResponseFail, []));
        Assert.IsFalse(await queued.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.IsFalse(clip.PasteCurrentFiles());

        using var stop = new CancellationTokenSource();
        var cancelled = Publish(clip, "d", stop.Token);
        stop.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => cancelled);
        clip.OnDataReceived(ack);
        Assert.IsFalse(clip.PasteCurrentFiles());
        var revoked = Publish(clip, "e");
        clip.RevokeFiles();
        Assert.IsFalse(await revoked);
        clip.OnDataReceived(ack);
        var disconnected = Publish(clip, "f");
        clip.OnDisconnected();
        Assert.IsFalse(await disconnected);
    }

    [TestMethod]
    public async Task ShortFormatListsRoundTripAllNamesWithoutTruncation()
    {
        List<byte[]> sent = [];
        var clip = OpenClipboard(CreateCapturingStaticMux("cliprdr", sent, out _), CbStreamFileClipEnabled);
        void Check(params string?[] names)
        {
            var packet = sent[^1];
            ushort flags = BinaryPrimitives.ReadUInt16LittleEndian(packet.AsSpan(2));
            Assert.AreEqual(CbAsciiNames, flags);
            Assert.AreEqual(8 + 36 * names.Length, packet.Length);
            Assert.IsTrue(TryParseFormatList(packet.AsSpan(8), flags, false, out var entries));
            CollectionAssert.AreEquivalent(names, entries.Select(e => e.Name).ToArray());
            clip.OnDataReceived(BuildPacket(CbFormatListResponse, CbResponseOk, []));
        }
        Assert.IsTrue(clip.SetClipboard(new(Text: "x", RtfBytes: "test"u8.ToArray(), HtmlBytes: "test"u8.ToArray())));
        Check(null, "Rich Text Format", "HTML Format");
        var publish = Publish(clip, "a");
        Check("FileGroupDescriptorW", "FileContents");
        Assert.IsTrue(await publish);
    }

    [TestMethod]
    [DataRow(0x06u)]
    [DataRow(0x16u)]
    [DataRow(0x26u)]
    [DataRow(0x36u)]
    public async Task LockIsQueuedBeforeReentrantReadAndSubscriberFailuresAreIsolated(uint flags)
    {
        CliprdrChannel? clip = null;
        List<byte[]> wire = [];
        Task<byte[]>? read = null;
        var mux = new StaticChannelMux((_, chunk) =>
        {
            if (BinaryPrimitives.ReadUInt16LittleEndian(chunk.AsSpan(8)) == CbLockClipData)
                clip!.DrainPendingEventsOutsideLocks();
            wire.Add(chunk[8..]);
        });
        clip = OpenClipboard(mux, flags);
        clip.FilesReceived += _ => throw new InvalidOperationException();
        clip.FilesReceived += list => read = clip.ReadRemoteFileRangeAsync(list.Epoch, 0, 0, 1);
        clip.OnDataReceived(BuildLongFormatList((0xC055u, "FileGroupDescriptorW"), (0xC056u, "FileContents")));
        byte[] descriptors = SerializeFileGroupDescriptorW([new HvRdpFileDescriptor("a", false, 1, null, 0)]);
        wire.Clear();
        clip.OnDataReceived(BuildPacket(CbFormatDataResponse, CbResponseOk, descriptors));
        clip.DrainPendingEventsOutsideLocks();
        Assert.IsNotNull(read);
        bool locked = (flags & CbCanLockClipData) != 0;
        Assert.AreEqual(locked ? 2 : 1, wire.Count);
        if (locked)
        {
            Assert.AreEqual(CbLockClipData, BitConverter.ToUInt16(wire[0]));
            Assert.AreEqual(BitConverter.ToUInt32(wire[0], 8), BitConverter.ToUInt32(wire[1], 32));
        }
        Assert.AreEqual(CbFileContentsRequest, BitConverter.ToUInt16(wire[^1]));
        Assert.AreEqual(locked ? 28 : 24, wire[^1].Length - 8);
        clip.OnDataReceived(BuildPacket(CbFileContentsResponse, CbResponseOk, [.. wire[^1][8..12], 1]));
        CollectionAssert.AreEqual(new byte[] { 1 }, await read);
    }
}

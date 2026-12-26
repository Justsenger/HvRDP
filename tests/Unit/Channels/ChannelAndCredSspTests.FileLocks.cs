using HvRDP.Channels;

namespace HvRDP.Tests;

public sealed partial class ChannelAndCredSspTests
{
    [TestMethod]
    public async Task ShuffledFormatsAndFileLockCapacity()
    {
        var packets = new List<byte[]>();
        var mux = CreateCapturingStaticMux("cliprdr", packets, out ushort id);
        var clip = new CliprdrChannel(mux, () => { }, () => true, true);
        mux.Register(clip);
        mux.BindServerChannelIds([id]);
        clip.OnDataReceived(BuildServerClipCaps(0x3e));
        clip.OnDataReceived(CliprdrChannel.BuildPacket(1, 0, []));
        clip.OnDataReceived(CliprdrChannel.BuildPacket(3, 1, []));
        var rng = new Random(20348);
        int published = 0;
        clip.ClipboardReceived += _ => published++;
        for (int i = 0; i < 100; i++)
        {
            uint first = (uint)rng.Next(0xc000, 0xfffc);
            (uint, string?)[] list = [(8, null), (13, null), (17, null), (first, "PNG"),
                (first + 1, "HTML Format"), (first + 2, "Rich Text Format"), (first + 3, "Private")];
            rng.Shuffle(list);
            clip.OnDataReceived(BuildLongFormatList(list));
            var seen = new HashSet<uint>();
            for (int j = 0; j < 6; j++)
            {
                Assert.AreEqual(i, published);
                uint key = BitConverter.ToUInt32(packets[^1], 8);
                Assert.IsTrue(key != first + 3 && seen.Add(key));
                clip.OnDataReceived(CliprdrChannel.BuildPacket(5, 1, [65, 0, 0, 0]));
                clip.DrainPendingEventsOutsideLocks();
            }
            Assert.AreEqual(i + 1, published);
        }
        var announced = clip.AnnounceFilesAsync([new("test.bin", false, 1, null, 0)],
            (_, _, _, _, _) => Task.FromResult<byte[]?>([21]));
        clip.OnDataReceived(CliprdrChannel.BuildPacket(3, 1, []));
        Assert.IsTrue(await announced);
        void Control(ushort type, uint key) => clip.OnDataReceived(CliprdrChannel.BuildPacket(type, 0, BitConverter.GetBytes(key)));
        bool Read(uint key)
        {
            byte[] request = BuildFileContentsRequest(1, 0, 2, 0, 1);
            clip.OnDataReceived(CliprdrChannel.BuildPacket(8, 0, [.. request.AsSpan(8), .. BitConverter.GetBytes(key)]));
            return packets[^1][2] == 1;
        }
        for (uint i = 1; i <= 32; i++) Control(10, i);
        for (uint i = 1; i <= 32; i++) Assert.AreEqual(i <= 16, Read(i));
        Control(11, 2);
        Control(10, 32);
        Assert.IsFalse(Read(2));
        Assert.IsTrue(Read(32));
        mux.DisconnectAll();
    }

    [TestMethod]
    public async Task ClipboardFileLockLifecycleAndConcurrency()
    {
        var packets = new List<byte[]>();
        var mux = CreateCapturingStaticMux("cliprdr", packets, out ushort id);
        var clip = new CliprdrChannel(mux, () => { }, () => true, true);
        mux.Register(clip);
        mux.BindServerChannelIds([id]);
        clip.OnDataReceived(BuildServerClipCaps(0x3e));
        clip.OnDataReceived(CliprdrChannel.BuildPacket(1, 0, []));
        void Ack() => clip.OnDataReceived(CliprdrChannel.BuildPacket(3, 1, []));
        Ack();
        byte[] png = [137,80,78,71,13,10,26,10,0,128,0];
        byte[] v5 = new byte[124 + 4];
        v5[0] = 124;
        v5[^1] = 127;
        Assert.IsTrue(clip.SetClipboard(new("abc", new byte[] { 40 }, "H"u8.ToArray(), v5, png, "R"u8.ToArray())));
        byte[] offer = packets[^1];
        Ack();
        var formats = new Dictionary<uint,byte[]>();
        foreach (uint format in new uint[] { 8,13,17,0xc001,0xc004,0xc005 })
        {
            clip.OnDataReceived(BuildFormatDataRequest(format));
            Assert.AreEqual((byte)1, packets[^1][2]);
            formats[format] = packets[^1];
        }
        HvRdpClipboardSnapshot? received = null;
        clip.ClipboardReceived += x => received = x;
        clip.OnDataReceived(offer);
        for (int i = 0; i < 6; i++)
        {
            Assert.IsNull(received);
            clip.OnDataReceived(formats[BitConverter.ToUInt32(packets[^1], 8)]);
            clip.DrainPendingEventsOutsideLocks();
        }
        Assert.AreEqual("abc", received!.Text);
        CollectionAssert.AreEqual(png, received.PngBytes!.Value.ToArray());
        CollectionAssert.AreEqual(v5, received.DibV5Bytes!.Value.ToArray());
        CollectionAssert.AreEqual(new byte[] { 40 }, received.DibBytes!.Value.ToArray());
        CollectionAssert.AreEqual("R"u8.ToArray(), received.RtfBytes!.Value.ToArray());
        CollectionAssert.AreEqual("H"u8.ToArray(), received.HtmlBytes!.Value.ToArray());
        HvRdpFileDescriptor[] files = [new("a.bin", false, 1L << 34, null, 0)];
        var ack = clip.AnnounceFilesAsync(files, (_, _, offset, _, _) =>
            Task.FromResult<byte[]?>(BitConverter.GetBytes(offset)));
        Ack();
        Assert.IsTrue(await ack);
        byte[] key = BitConverter.GetBytes(42);
        clip.OnDataReceived(CliprdrChannel.BuildPacket(10, 0, key));
        Assert.IsTrue(clip.SetClipboard(new("updated")));
        byte[] req = BuildFileContentsRequest(7, 0, 2, 1L << 33, 8);
        void Read() => clip.OnDataReceived(CliprdrChannel.BuildPacket(8, 0, [.. req.AsSpan(8), .. key]));
        Read();
        Assert.AreEqual(1L << 33, BitConverter.ToInt64(packets[^1], 12));
        clip.OnDataReceived(CliprdrChannel.BuildPacket(11, 0, key));
        Read();
        Assert.AreEqual((byte)2, packets[^1][2]);
        uint epoch = 0;
        clip.FilesReceived += list => epoch = list.Epoch;
        clip.OnDataReceived(BuildLongFormatList((0xc123,"FileGroupDescriptorW")));
        clip.OnDataReceived(CliprdrChannel.BuildPacket(5, 1, CliprdrChannel.SerializeFileGroupDescriptorW(files)));
        clip.DrainPendingEventsOutsideLocks();
        var range = clip.ReadRemoteFileRangeAsync(epoch, 0, 1L << 33, 1);
        Assert.AreEqual((byte)10, packets[^2][0]);
        byte[] token = packets[^2][8..];
        CollectionAssert.AreEqual(token, packets[^1][32..]);
        clip.OnDataReceived(CliprdrChannel.BuildPacket(2, 0, []));
        clip.OnDataReceived(CliprdrChannel.BuildPacket(9, 1, [.. token, 99]));
        Assert.AreEqual((byte)99, (await range)[0]);
        CollectionAssert.AreEqual(CliprdrChannel.BuildPacket(11, 0, token), packets[^1]);
        mux.DisconnectAll();
    }

    [TestMethod]
    public async Task Cliprdr_EpochLockReusedAcrossConcurrentReads_AndDefersLocalFormatListUntilDrain()
    {
        List<byte[]> packets = [];
        var mux = CreateCapturingStaticMux("cliprdr", packets, out ushort id);
        var clip = new CliprdrChannel(mux, () => { }, () => true, initialEnableRemoteFileLists: true);
        mux.Register(clip);
        mux.BindServerChannelIds([id]);
        clip.OnDataReceived(BuildServerClipCaps(0x3E));
        clip.OnDataReceived(CliprdrChannel.BuildPacket(1, 0, []));
        clip.OnDataReceived(CliprdrChannel.BuildPacket(3, 1, []));

        HvRdpFileDescriptor[] files = [new("stream.bin", false, 12 * 1024 * 1024L, null, 0)];
        uint epoch = 0;
        clip.FilesReceived += list => epoch = list.Epoch;

        packets.Clear();
        clip.OnDataReceived(BuildLongFormatList((0xC123u, "FileGroupDescriptorW")));
        clip.OnDataReceived(CliprdrChannel.BuildPacket(5, 1, CliprdrChannel.SerializeFileGroupDescriptorW(files)));
        clip.DrainPendingEventsOutsideLocks();

        // Single epoch CB_LOCK_CLIPDATA sent immediately when FileGroupDescriptorW arrives (0 file reads).
        var lockPackets = packets.Where(p => BitConverter.ToUInt16(p, 0) == CliprdrChannel.CbLockClipData).ToList();
        Assert.AreEqual(1, lockPackets.Count);
        uint lockId = BitConverter.ToUInt32(lockPackets[0], 8);
        Assert.AreNotEqual(0u, lockId);

        // Cancelled probe must NOT unlock the still-active epoch.
        packets.Clear();
        using (var cts = new CancellationTokenSource())
        {
            var probe = clip.ReadRemoteFileRangeAsync(epoch, 0, 0, 16, cts.Token);
            cts.Cancel();
            await Assert.ThrowsExactlyAsync<TaskCanceledException>(() => probe);
        }
        Assert.IsFalse(packets.Any(p => BitConverter.ToUInt16(p, 0) == CliprdrChannel.CbUnlockClipData));

        // 12 concurrent chunk reads reuse the exact same epoch lockId without emitting extra CB_LOCK_CLIPDATA.
        packets.Clear();
        var tasks = Enumerable.Range(0, 12).Select(i => clip.ReadRemoteFileRangeAsync(epoch, 0, i * 16L, 16)).ToArray();
        Assert.AreEqual(0, packets.Count(p => BitConverter.ToUInt16(p, 0) == CliprdrChannel.CbLockClipData));
        var reqs = packets.Where(p => BitConverter.ToUInt16(p, 0) == CliprdrChannel.CbFileContentsRequest).ToList();
        Assert.AreEqual(12, reqs.Count);
        uint[] streamIds = new uint[12];
        for (int i = 0; i < 12; i++)
        {
            Assert.AreEqual(36, reqs[i].Length);
            streamIds[i] = BitConverter.ToUInt32(reqs[i], 8);
            Assert.AreEqual(lockId, BitConverter.ToUInt32(reqs[i], 32));
        }

        // Host replaces clipboard mid-transfer: CB_FORMAT_LIST and CB_UNLOCK_CLIPDATA must be deferred until all 12 complete.
        packets.Clear();
        Assert.IsTrue(clip.SetClipboard(new("LabLockChanged")));
        Assert.AreEqual(0, packets.Count);

        for (int i = 0; i < 11; i++)
        {
            byte[] body = new byte[20];
            BitConverter.TryWriteBytes(body, streamIds[i]);
            body[4] = (byte)(i + 1);
            clip.OnDataReceived(CliprdrChannel.BuildPacket(CliprdrChannel.CbFileContentsResponse, CliprdrChannel.CbResponseOk, body));
            Assert.AreEqual(0, packets.Count);
        }

        // Completing the 12th chunk must immediately emit CB_UNLOCK_CLIPDATA(lockId) followed by deferred CB_FORMAT_LIST.
        byte[] lastBody = new byte[20];
        BitConverter.TryWriteBytes(lastBody, streamIds[11]);
        lastBody[4] = 12;
        clip.OnDataReceived(CliprdrChannel.BuildPacket(CliprdrChannel.CbFileContentsResponse, CliprdrChannel.CbResponseOk, lastBody));
        byte[][] results = await Task.WhenAll(tasks);
        for (int i = 0; i < 12; i++)
            Assert.AreEqual((byte)(i + 1), results[i][0]);

        Assert.AreEqual(2, packets.Count);
        Assert.AreEqual(CliprdrChannel.CbUnlockClipData, BitConverter.ToUInt16(packets[0], 0));
        Assert.AreEqual(lockId, BitConverter.ToUInt32(packets[0], 8));
        Assert.AreEqual(CliprdrChannel.CbFormatList, BitConverter.ToUInt16(packets[1], 0));

        // Unused locked epoch unlocks immediately when superseded by a new remote format list.
        clip.OnDataReceived(CliprdrChannel.BuildPacket(CliprdrChannel.CbFormatListResponse, CliprdrChannel.CbResponseOk, []));
        packets.Clear();
        clip.OnDataReceived(BuildLongFormatList((0xC123u, "FileGroupDescriptorW")));
        clip.OnDataReceived(CliprdrChannel.BuildPacket(5, 1, CliprdrChannel.SerializeFileGroupDescriptorW(files)));
        uint secondLockId = BitConverter.ToUInt32(packets.Single(p => BitConverter.ToUInt16(p, 0) == CliprdrChannel.CbLockClipData), 8);
        packets.Clear();
        clip.OnDataReceived(BuildLongFormatList((CliprdrChannel.CfUnicodeText, null)));
        var unusedUnlock = packets.Single(p => BitConverter.ToUInt16(p, 0) == CliprdrChannel.CbUnlockClipData);
        Assert.AreEqual(secondLockId, BitConverter.ToUInt32(unusedUnlock, 8));

        mux.DisconnectAll();
    }
}

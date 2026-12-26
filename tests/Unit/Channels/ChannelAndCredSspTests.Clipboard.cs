using System.Buffers.Binary;
using System.Text;
using HvRDP.Channels;

namespace HvRDP.Tests;

public sealed partial class ChannelAndCredSspTests
{
    [TestMethod]
    public void CliprdrChannel_PathSanitizer_BlocksTraversalDriveAdsControlAndReservedWin32Devices()
    {
        Assert.IsTrue(CliprdrChannel.TryNormalizeSafeRelativePath("docs/readme.md", isDirectory: false, out string p1));
        Assert.AreEqual(@"docs\readme.md", p1);

        Assert.IsTrue(CliprdrChannel.TryNormalizeSafeRelativePath("folder/sub/", isDirectory: true, out string p2));
        Assert.AreEqual(@"folder\sub", p2);

        string[] malicious =
        [
            "",
            "   ",
            @"..\secret.txt",
            @"a\..\..\windows\system32\cmd.exe",
            @"/etc/passwd",
            @"\Windows\win.ini",
            @"\\server\share\file.txt",
            @"C:\Users\Admin\file.txt",
            @"report.pdf:Zone.Identifier",
            "bad\0name.txt",
            "bad\nname.txt",
            "CON",
            "con.txt",
            @"sub\NUL.log",
            @"sub\COM1",
            @"sub\lpt9.dat",
            "COM\u00B9.txt",
            "trailingdot.",
            "trailingspace ",
            "wild*.txt",
            new string('a', 260),
        ];

        foreach (string bad in malicious)
        {
            Assert.IsFalse(
                CliprdrChannel.TryNormalizeSafeRelativePath(bad, isDirectory: false, out _),
                $"Expected path sanitizer to reject '{bad}'.");
        }
    }

    [TestMethod]
    public void CliprdrChannel_PortedSelftest_ZeroInitFormatListUnWedgeQuarantineAndRecovery()
    {
        var outbound = new List<byte[]>();
        var mux = CreateCapturingStaticMux("cliprdr", outbound, out ushort chId);
        int pasteCount = 0;

        var clip = new CliprdrChannel(mux, () => { }, () => { pasteCount++; return true; }, initialEnableRemoteFileLists: true);
        mux.Register(clip);
        mux.BindServerChannelIds([chId]);

        var availHistory = new List<bool>();
        var receivedSnaps = new List<HvRdpClipboardSnapshot>();
        clip.AvailabilityChanged += a => availHistory.Add(a);
        clip.ClipboardReceived += s => receivedSnaps.Add(s);

        // 1. Server sends CB_CLIP_CAPS (long names + stream fileclip) + CB_MONITOR_READY
        clip.OnDataReceived(BuildServerClipCaps(
            CliprdrChannel.CbUseLongFormatNames | CliprdrChannel.CbStreamFileClipEnabled | CliprdrChannel.CbHugeFileSupportEnabled));
        clip.OnDataReceived(CliprdrChannel.BuildPacket(CliprdrChannel.CbMonitorReady, 0, []));
        clip.DrainPendingEventsOutsideLocks();

        // Must immediately emit CB_CLIP_CAPS + initial 0-format CB_FORMAT_LIST without setting waitingListAck!
        Assert.IsTrue(clip.IsAvailable);
        Assert.IsTrue(clip.SupportsStreamingFiles);
        Assert.AreEqual(1, availHistory.Count);
        Assert.IsTrue(availHistory[0]);
        Assert.AreEqual(2, outbound.Count);
        Assert.AreEqual(CliprdrChannel.CbClipCaps, BinaryPrimitives.ReadUInt16LittleEndian(outbound[0].AsSpan(0, 2)));
        Assert.AreEqual(CliprdrChannel.CbFormatList, BinaryPrimitives.ReadUInt16LittleEndian(outbound[1].AsSpan(0, 2)));
        Assert.AreEqual(0u, BinaryPrimitives.ReadUInt32LittleEndian(outbound[1].AsSpan(4, 4))); // 0-format empty list!
        Assert.AreEqual(Timeout.Infinite, clip.CheckTimeoutsAndGetWaitMs((ulong)Environment.TickCount64));

        // 2. The host publishes data and the virtual machine requests its contents.
        outbound.Clear();
        Assert.IsTrue(clip.SetClipboard(new HvRdpClipboardSnapshot(Text: "Alpha", HtmlBytes: "<b>Hi</b>"u8.ToArray())));
        Assert.AreEqual(1, outbound.Count); // Single CB_FORMAT_LIST sent; waitingListAck = true

        // Rapid burst while waitingListAck is true must coalesce (0 additional wire lists until ACK or 3s timeout!)
        for (int i = 0; i < 10; i++)
            Assert.IsTrue(clip.SetClipboard(new HvRdpClipboardSnapshot(Text: $"Burst-{i}")));
        Assert.AreEqual(1, outbound.Count);

        // Un-wedge after 3,000 ms without server ACK -> emits coalesced latest format list
        ulong future3s = (ulong)Environment.TickCount64 + CliprdrChannel.ListAckTimeoutMs + 10;
        _ = clip.CheckTimeoutsAndGetWaitMs(future3s);
        Assert.AreEqual(2, outbound.Count);
        clip.OnDataReceived(CliprdrChannel.BuildPacket(CliprdrChannel.CbFormatListResponse, CliprdrChannel.CbResponseOk, []));

        // Request unknown format 99 -> FAIL; request CF_UNICODETEXT (13) -> "Burst-9\0"
        outbound.Clear();
        clip.OnDataReceived(BuildFormatDataRequest(99));
        Assert.AreEqual(CliprdrChannel.CbResponseFail, BinaryPrimitives.ReadUInt16LittleEndian(outbound[^1].AsSpan(2, 2)));

        clip.OnDataReceived(BuildFormatDataRequest(CliprdrChannel.CfUnicodeText));
        Assert.AreEqual(CliprdrChannel.CbResponseOk, BinaryPrimitives.ReadUInt16LittleEndian(outbound[^1].AsSpan(2, 2)));
        Assert.AreEqual("Burst-9", Encoding.Unicode.GetString(outbound[^1].AsSpan(8, outbound[^1].Length - 10)));

        // 3. New server advertisement while previous request is in-flight must NOT misattribute old reply!
        outbound.Clear();
        clip.OnDataReceived(BuildLongFormatList((CliprdrChannel.CfUnicodeText, null)));
        // Sent: CB_FORMAT_LIST_RESPONSE + CB_FORMAT_DATA_REQUEST(13)
        Assert.AreEqual(2, outbound.Count);
        Assert.AreEqual(CliprdrChannel.CbFormatDataRequest, BinaryPrimitives.ReadUInt16LittleEndian(outbound[1].AsSpan(0, 2)));

        // Second server advertisement arrives BEFORE old response
        outbound.Clear();
        clip.OnDataReceived(BuildLongFormatList((CliprdrChannel.CfUnicodeText, null)));
        Assert.AreEqual(1, outbound.Count); // Only CB_FORMAT_LIST_RESPONSE; no concurrent second request while slot busy!

        // Old reply "Stale" arrives -> discarded, immediately issues new CB_FORMAT_DATA_REQUEST for second advertisement!
        outbound.Clear();
        clip.OnDataReceived(BuildUtf16DataResponse("Stale"));
        clip.DrainPendingEventsOutsideLocks();
        Assert.AreEqual(0, receivedSnaps.Count);
        Assert.AreEqual(1, outbound.Count);
        Assert.AreEqual(CliprdrChannel.CbFormatDataRequest, BinaryPrimitives.ReadUInt16LittleEndian(outbound[0].AsSpan(0, 2)));

        // Fresh reply "Fresh" arrives -> delivered!
        clip.OnDataReceived(BuildUtf16DataResponse("Fresh"));
        clip.DrainPendingEventsOutsideLocks();
        Assert.AreEqual(1, receivedSnaps.Count);
        Assert.AreEqual("Fresh", receivedSnaps[0].Text);

        // 4. Unanswered remote request quarantines after 30,000 ms, then recovers cleanly when late reply arrives
        clip.OnDataReceived(BuildLongFormatList((CliprdrChannel.CfUnicodeText, null)));
        ulong quarantineTick = (ulong)Environment.TickCount64 + CliprdrChannel.RemoteRequestTimeoutMs + 50;
        Assert.AreEqual(Timeout.Infinite, clip.CheckTimeoutsAndGetWaitMs(quarantineTick));
        clip.DrainPendingEventsOutsideLocks();
        Assert.IsFalse(clip.IsAvailable);
        Assert.AreEqual(2, availHistory.Count);
        Assert.IsFalse(availHistory[1]);
        Assert.IsFalse(clip.SetClipboard(new HvRdpClipboardSnapshot(Text: "BlockedWhileQuarantined")));

        // Repeated MonitorReady or server FormatList during quarantine must NOT clear quarantine or issue a second request
        outbound.Clear();
        clip.OnDataReceived(CliprdrChannel.BuildPacket(CliprdrChannel.CbMonitorReady, 0, []));
        Assert.IsFalse(clip.IsAvailable);
        Assert.AreEqual(0, outbound.Count);

        clip.OnDataReceived(BuildLongFormatList((CliprdrChannel.CfUnicodeText, null)));
        Assert.AreEqual(1, outbound.Count); // Only FormatListResponse ACK

        // Late reply finally arrives -> discarded, un-quarantines, and immediately fetches latest queued advertisement!
        outbound.Clear();
        clip.OnDataReceived(BuildUtf16DataResponse("LateDiscarded"));
        clip.DrainPendingEventsOutsideLocks();
        Assert.IsTrue(clip.IsAvailable);
        Assert.AreEqual(1, receivedSnaps.Count); // Late reply NOT delivered
        Assert.AreEqual(1, outbound.Count); // Fresh request sent!

        clip.OnDataReceived(BuildUtf16DataResponse("Recovered"));
        clip.DrainPendingEventsOutsideLocks();
        Assert.AreEqual(2, receivedSnaps.Count);
        Assert.AreEqual("Recovered", receivedSnaps[1].Text);
        Assert.AreEqual(0, pasteCount);
    }

    [TestMethod]
    public void CliprdrChannel_EmptyLocalAndPrivateRemoteSelectionsRevokeOwnership()
    {
        var sent = new List<byte[]>();
        var mux = CreateCapturingStaticMux("cliprdr", sent, out ushort id);
        int wakes = 0;
        var clip = new CliprdrChannel(mux, () => wakes++, () => true, true);
        mux.Register(clip);
        mux.BindServerChannelIds([id]);
        Assert.IsFalse(clip.SetClipboard(new()));
        clip.OnDataReceived(BuildServerClipCaps(CliprdrChannel.CbUseLongFormatNames));
        clip.OnDataReceived(CliprdrChannel.BuildPacket(CliprdrChannel.CbMonitorReady, 0, []));
        Assert.IsTrue(clip.SetClipboard(new("before")));
        Assert.IsTrue(clip.SetClipboard(new()));
        clip.OnDataReceived(CliprdrChannel.BuildPacket(CliprdrChannel.CbFormatListResponse, CliprdrChannel.CbResponseOk, []));
        CollectionAssert.AreEqual(CliprdrChannel.BuildPacket(CliprdrChannel.CbFormatList, 0, []), sent[^1]);
        clip.OnDataReceived(BuildFormatDataRequest(CliprdrChannel.CfUnicodeText));
        Assert.AreEqual(CliprdrChannel.CbResponseFail, BinaryPrimitives.ReadUInt16LittleEndian(sent[^1].AsSpan(2)));
        var epochs = new List<uint>();
        clip.RemoteClipboardReset += epochs.Add;
        wakes = 0;
        clip.OnDataReceived(BuildLongFormatList((0xC042u, "Private")));
        clip.OnDataReceived(CliprdrChannel.BuildPacket(CliprdrChannel.CbFormatList, 0, []));
        Assert.AreEqual(2, wakes);
        Assert.IsEmpty(epochs);
        clip.DrainPendingEventsOutsideLocks();
        CollectionAssert.AreEqual(new uint[] { 1, 2 }, epochs);
    }

    [TestMethod]
    public async Task CliprdrChannel_StreamingFiles64BitBidirectionalAndEpochInvalidation()
    {
        var outbound = new List<byte[]>();
        var mux = CreateCapturingStaticMux("cliprdr", outbound, out ushort chId);
        int ctrlVInjected = 0;

        var clip = new CliprdrChannel(mux, () => { }, () => { ctrlVInjected++; return true; }, initialEnableRemoteFileLists: true);
        mux.Register(clip);
        mux.BindServerChannelIds([chId]);

        clip.OnDataReceived(BuildServerClipCaps(
            CliprdrChannel.CbUseLongFormatNames | CliprdrChannel.CbStreamFileClipEnabled | CliprdrChannel.CbHugeFileSupportEnabled));
        clip.OnDataReceived(CliprdrChannel.BuildPacket(CliprdrChannel.CbMonitorReady, 0, []));

        // 1. The host announces a file larger than 4 GiB to exercise 64-bit sizes.
        const long hugeSize = 5_000_000_000L; // > 4 GiB
        byte[] sampleRange = [0xDE, 0xAD, 0xBE, 0xEF, 0xCA, 0xFE, 0xBA, 0xBE];
        outbound.Clear();

        Task<bool> announceTask = clip.AnnounceFilesAsync(
            [new HvRdpFileDescriptor(@"releases\disk.vhdx", IsDirectory: false, hugeSize, DateTimeOffset.UtcNow, 0)],
            (idx, querySize, offset, count, _) =>
            {
                if (idx != 0)
                    return Task.FromResult<byte[]?>(null);
                if (querySize)
                {
                    byte[] sz = new byte[8];
                    BinaryPrimitives.WriteUInt64LittleEndian(sz, (ulong)hugeSize);
                    return Task.FromResult<byte[]?>(sz);
                }
                Assert.AreEqual(0x1_0000_0000L, offset); // 4 GiB offset!
                if (count == 0) return Task.FromResult<byte[]?>([]);
                Assert.AreEqual(8, count);
                return Task.FromResult<byte[]?>(sampleRange);
            });

        // Cannot paste before server ACKs CB_FORMAT_LIST_RESPONSE
        Assert.IsFalse(clip.PasteCurrentFiles());
        clip.OnDataReceived(CliprdrChannel.BuildPacket(CliprdrChannel.CbFormatListResponse, CliprdrChannel.CbResponseOk, []));
        Assert.IsTrue(await announceTask);
        Assert.IsTrue(clip.PasteCurrentFiles());
        Assert.AreEqual(1, ctrlVInjected);

        // Server requests FileGroupDescriptorW
        outbound.Clear();
        clip.OnDataReceived(BuildFormatDataRequest(CliprdrChannel.LocalFormatFileGroupDescriptorW));
        Assert.AreEqual(1, outbound.Count);
        Assert.AreEqual(CliprdrChannel.CbResponseOk, BinaryPrimitives.ReadUInt16LittleEndian(outbound[0].AsSpan(2, 2)));
        Assert.AreEqual(4 + HvRdpLimits.FileDescriptorEntryBytes, outbound[0].Length - 8);

        // Server requests FILECONTENTS_SIZE and 64-bit offset FILECONTENTS_RANGE
        outbound.Clear();
        clip.OnDataReceived(BuildFileContentsRequest(streamId: 71, listIndex: 0, CliprdrChannel.FileContentsSize, offset: 0, cbRequested: 8));
        await WaitUntilCountAsync(outbound, 1);
        Assert.AreEqual(CliprdrChannel.CbResponseOk, BinaryPrimitives.ReadUInt16LittleEndian(outbound[0].AsSpan(2, 2)));
        Assert.AreEqual(71u, BinaryPrimitives.ReadUInt32LittleEndian(outbound[0].AsSpan(8, 4)));
        Assert.AreEqual((ulong)hugeSize, BinaryPrimitives.ReadUInt64LittleEndian(outbound[0].AsSpan(12, 8)));

        outbound.Clear();
        clip.OnDataReceived(BuildFileContentsRequest(streamId: 72, listIndex: 0, CliprdrChannel.FileContentsRange, offset: 0x1_0000_0000L, cbRequested: 8));
        await WaitUntilCountAsync(outbound, 1);
        CollectionAssert.AreEqual(sampleRange, outbound[0].AsSpan(12, 8).ToArray());

        outbound.Clear();
        clip.OnDataReceived(BuildFileContentsRequest(74, 0, CliprdrChannel.FileContentsRange, 0x1_0000_0000L, 0));
        await WaitUntilCountAsync(outbound, 1);
        Assert.AreEqual(12, outbound[0].Length);
        Assert.AreEqual(CliprdrChannel.CbResponseOk, BinaryPrimitives.ReadUInt16LittleEndian(outbound[0].AsSpan(2)));

        // Out-of-bounds listIndex = 1 -> immediate CB_RESPONSE_FAIL
        outbound.Clear();
        clip.OnDataReceived(BuildFileContentsRequest(streamId: 73, listIndex: 1, CliprdrChannel.FileContentsSize, offset: 0, cbRequested: 8));
        Assert.AreEqual(CliprdrChannel.CbResponseFail, BinaryPrimitives.ReadUInt16LittleEndian(outbound[0].AsSpan(2, 2)));

        // 2. Stream files from the virtual machine and invalidate the previous epoch.
        HvRdpRemoteFileList? remoteList = null;
        clip.FilesReceived += fl => remoteList = fl;

        outbound.Clear();
        clip.OnDataReceived(BuildLongFormatList((0xC055u, "FileGroupDescriptorW"), (0xC056u, "FileContents")));
        Assert.IsFalse(clip.PasteCurrentFiles()); // Server format list revokes local file ownership!

        byte[] remoteFgd = CliprdrChannel.SerializeFileGroupDescriptorW(
            [new HvRdpFileDescriptor(@"logs\trace.bin", IsDirectory: false, 9_000_000_000L, DateTimeOffset.UtcNow, 0)]);
        clip.OnDataReceived(CliprdrChannel.BuildPacket(CliprdrChannel.CbFormatDataResponse, CliprdrChannel.CbResponseOk, remoteFgd));
        clip.DrainPendingEventsOutsideLocks();

        Assert.IsNotNull(remoteList);
        uint epoch = remoteList.Value.Epoch;
        Assert.AreEqual(1, remoteList.Value.Entries.Count);
        Assert.AreEqual(@"logs\trace.bin", remoteList.Value.Entries[0].RelativePath);

        outbound.Clear();
        Task<long> remoteSizeTask = clip.ReadRemoteFileSizeAsync(epoch, 0);
        Assert.AreEqual(1, outbound.Count);
        uint issuedStreamId = BinaryPrimitives.ReadUInt32LittleEndian(outbound[0].AsSpan(8, 4));

        byte[] sizeRespBody = new byte[12];
        BinaryPrimitives.WriteUInt32LittleEndian(sizeRespBody.AsSpan(0, 4), issuedStreamId);
        BinaryPrimitives.WriteUInt64LittleEndian(sizeRespBody.AsSpan(4, 8), 9_000_000_000UL);
        clip.OnDataReceived(CliprdrChannel.BuildPacket(CliprdrChannel.CbFileContentsResponse, CliprdrChannel.CbResponseOk, sizeRespBody));
        Assert.AreEqual(9_000_000_000L, await remoteSizeTask);

        outbound.Clear();
        Task<byte[]> empty = clip.ReadRemoteFileRangeAsync(epoch, 0, 0, 0);
        clip.OnDataReceived(CliprdrChannel.BuildPacket(CliprdrChannel.CbFileContentsResponse, CliprdrChannel.CbResponseOk, outbound[0].AsSpan(8, 4)));
        Assert.IsEmpty(await empty);

        // New server CB_FORMAT_LIST invalidates old epoch and cancels in-flight remote stream
        outbound.Clear();
        Task<byte[]> cancelledRangeTask = clip.ReadRemoteFileRangeAsync(epoch, 0, offset: 0, count: 16);
        clip.OnDataReceived(BuildLongFormatList((CliprdrChannel.CfUnicodeText, null)));

        _ = await Assert.ThrowsExactlyAsync<HvRdpProtocolException>(async () => await cancelledRangeTask);
        _ = await Assert.ThrowsExactlyAsync<HvRdpProtocolException>(async () => await clip.ReadRemoteFileSizeAsync(epoch, 0));
    }

    [TestMethod]
    public async Task RemoteOffsetsRequireNegotiatedHugeFileSupport()
    {
        var outbound = new List<byte[]>();
        var mux = CreateCapturingStaticMux("cliprdr", outbound, out ushort id);
        var clip = new CliprdrChannel(mux, () => { }, () => true, initialEnableRemoteFileLists: true);
        mux.Register(clip);
        HvRdpRemoteFileList? selection = null;
        clip.FilesReceived += files => selection = files;
        foreach (uint flags in new uint[] { 0x1E, 0x3E, 0x1E })
        {
            mux.BindServerChannelIds([id]);
            clip.OnDataReceived(BuildServerClipCaps(flags));
            clip.OnDataReceived(CliprdrChannel.BuildPacket(CliprdrChannel.CbMonitorReady, 0, []));
            selection = null;
            clip.OnDataReceived(BuildLongFormatList((0xC055u, "FileGroupDescriptorW"), (0xC056u, "FileContents")));
            var descriptors = CliprdrChannel.SerializeFileGroupDescriptorW(
                [new HvRdpFileDescriptor("wide.bin", false, 4294971393L, null, 0)]);
            clip.OnDataReceived(CliprdrChannel.BuildPacket(CliprdrChannel.CbFormatDataResponse, CliprdrChannel.CbResponseOk, descriptors));
            clip.DrainPendingEventsOutsideLocks();
            Assert.IsNotNull(selection);
            foreach (long offset in new long[] { int.MaxValue, 1L << 31, 4294971386L, 0 })
            {
                outbound.Clear();
                Task<byte[]> read = clip.ReadRemoteFileRangeAsync(selection.Value.Epoch, 0, offset, 1);
                if (flags == 0x1E && offset > int.MaxValue)
                {
                    Assert.AreEqual(0, outbound.Count);
                    await Assert.ThrowsExactlyAsync<HvRdpProtocolException>(() => read);
                    continue;
                }
                Assert.AreEqual(1, outbound.Count);
                Assert.AreEqual(offset, BinaryPrimitives.ReadInt64LittleEndian(outbound[0].AsSpan(20)));
                byte[] body = [..outbound[0][8..12], 0x72];
                clip.OnDataReceived(CliprdrChannel.BuildPacket(CliprdrChannel.CbFileContentsResponse, CliprdrChannel.CbResponseOk, body));
                CollectionAssert.AreEqual(new byte[] { 0x72 }, await read);
            }
            clip.OnDisconnected();
        }
    }
}

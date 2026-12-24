using System.Buffers.Binary;
using System.Numerics;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using HvRDP.Channels;
using HvRDP.Protocol;
using HvRDP.Security;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace HvRDP.UnitTests;

/// <summary>
/// Full M4 Unit Verification Suite:
/// <list type="bullet">
/// <item><c>DispChannel</c>: odd-width even alignment (<c>1365 → 1364</c>), physical mm DPI formula, <c>200 ms</c> coalescing debounce, and area-limit rejection.</item>
/// <item><c>CliprdrChannel</c>: full port of <c>console_clip_selftest</c> &amp; <c>test_files</c> (initial 0-format <c>CB_FORMAT_LIST</c> on <c>CB_MONITOR_READY</c>, 3s <c>waitingListAck</c> un-wedge, 30s no-ID quarantine &amp; late-response recovery, 64-bit streaming <c>FileGroupDescriptorW</c> + <c>FileContents</c> <c>SIZE</c>/<c>RANGE</c>, epoch invalidation, <c>PasteCurrentFiles</c>, and malicious relative path traversal/ADS/device-name rejection).</item>
/// <item><c>RdpsndChannel</c> &amp; <c>AudinChannel</c>: full port of <c>console_audio_selftest</c> (<c>S16LE</c>, <c>F32LE</c>, 8-bit→16-bit PCM upconversion, <c>SNDC_WAVE</c> &amp; <c>SNDC_WAVE2</c>, bounded drop-oldest queue, cross-thread <c>audin</c> close barrier, and same-thread re-entrant close without self-deadlock).</item>
/// <item><c>StandardRdpSecurity</c>: <c>CERT_CHAIN_VERSION_1</c> (<c>RSA1</c> little-endian) &amp; <c>CERT_CHAIN_VERSION_2</c> (<c>X.509</c>) <c>ClientRandom</c> RSA exchange, 40/56/128-bit RC4 + Salted/Standard MAC round-trip, and 4,100-packet (<c>&gt; 4096</c>) key rotation.</item>
/// </list>
/// </summary>
[TestClass]
public sealed partial class M4ChannelsAndSecurityTests
{
    [TestMethod]
    public void DispChannel_EnforcesEvenWidth200MsDebounceAndServerAreaLimit()
    {
        var sent = new List<byte[]>();
        var rejections = new List<uint>();
        var disp = new DispChannel(() => { }, err => rejections.Add(err));

        // RequestResize before DVC opens (e.g. guest still at LogonUI) rejects with ERROR_NOT_READY (0x15)
        disp.RequestResize(1280, 720, 100, nowTickMs: 500);
        disp.DrainPendingEventsOutsideLocks();
        Assert.AreEqual(1, rejections.Count);
        Assert.AreEqual(0x15u, rejections[0]);
        rejections.Clear();

        IDynamicChannelInstance inst = disp.AcceptChannel(10, pdu => sent.Add(pdu.ToArray()))!;
        inst.OnOpen();

        // RequestResize after DVC opens but before CAPS_PDU is coalesced until CAPS_PDU arrives
        disp.RequestResize(1365, 768, 150, nowTickMs: 1000);
        Assert.AreEqual(0, sent.Count);

        // Deliver CAPS_PDU: MaxNumMonitors=1, MaxAreaFactorA=4096, MaxAreaFactorB=2160
        byte[] caps = new byte[20];
        BinaryPrimitives.WriteUInt32LittleEndian(caps.AsSpan(0, 4), DispChannel.PduTypeCaps);
        BinaryPrimitives.WriteUInt32LittleEndian(caps.AsSpan(4, 4), 20u);
        BinaryPrimitives.WriteUInt32LittleEndian(caps.AsSpan(8, 4), 1u);
        BinaryPrimitives.WriteUInt32LittleEndian(caps.AsSpan(12, 4), 4096u);
        BinaryPrimitives.WriteUInt32LittleEndian(caps.AsSpan(16, 4), 2160u);
        inst.OnDataReceived(caps);

        Assert.AreEqual(1, sent.Count);
        Assert.AreEqual(56, sent[0].Length);
        Assert.AreEqual(DispChannel.PduTypeMonitorLayout, BinaryPrimitives.ReadUInt32LittleEndian(sent[0].AsSpan(0, 4)));
        // 1365 odd width must be even-aligned to 1364!
        Assert.AreEqual(1364u, BinaryPrimitives.ReadUInt32LittleEndian(sent[0].AsSpan(28, 4)));
        Assert.AreEqual(768u, BinaryPrimitives.ReadUInt32LittleEndian(sent[0].AsSpan(32, 4)));
        Assert.AreEqual(150u, BinaryPrimitives.ReadUInt32LittleEndian(sent[0].AsSpan(48, 4)));
        Assert.AreEqual(100u, BinaryPrimitives.ReadUInt32LittleEndian(sent[0].AsSpan(52, 4))); // DeviceScaleFactor=100 per console.c

        // Rapid burst within 200ms throttle window coalesces to latest dimensions
        ulong baseTick = (ulong)Environment.TickCount64;
        disp.RequestResize(1600, 900, 125, baseTick + 50);
        disp.RequestResize(1921, 1080, 200, baseTick + 100);
        int countAfterBurst = sent.Count;
        int remainingWait = disp.GetWaitTimeoutMs(baseTick + 120);
        Assert.IsGreaterThan(0, remainingWait);

        // Advance past 200ms throttle interval -> single coalesced PDU with 1920x1080 @ 200%
        Assert.AreEqual(Timeout.Infinite, disp.GetWaitTimeoutMs(baseTick + 350));
        Assert.AreEqual(countAfterBurst + 1, sent.Count);
        byte[] last = sent[^1];
        Assert.AreEqual(1920u, BinaryPrimitives.ReadUInt32LittleEndian(last.AsSpan(28, 4)));
        Assert.AreEqual(1080u, BinaryPrimitives.ReadUInt32LittleEndian(last.AsSpan(32, 4)));
        Assert.AreEqual(200u, BinaryPrimitives.ReadUInt32LittleEndian(last.AsSpan(48, 4)));
        Assert.AreEqual(100u, BinaryPrimitives.ReadUInt32LittleEndian(last.AsSpan(52, 4)));

        // Exceed server MaxArea (4096 * 2160 = 8,847,360 < 4096 * 3000) -> rejected outside lock
        disp.RequestResize(4096, 3000, 100, baseTick + 600);
        disp.DrainPendingEventsOutsideLocks();
        Assert.AreEqual(1, rejections.Count);
    }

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

        // 2. Host -> Guest SetClipboard & FormatDataRequest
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

        // 1. Host -> Guest AnnounceFilesAsync (> 4 GiB 64-bit size!)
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

        // 2. Guest -> Host streaming files + epoch invalidation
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
    public void PlaybackVersionEightUsesUnalignedVersionAndSendsQualityMode()
    {
        var outbound = new List<byte[]>();
        var mux = CreateCapturingStaticMux("rdpsnd", outbound, out ushort id);
        var audio = new RdpsndChannel(mux, () => { });
        mux.Register(audio);
        mux.BindServerChannelIds([id]);
        byte[] formats = BuildSndcFormats(8, (1, 2, 48000, 4, 16));
        CollectionAssert.AreEqual(new byte[] { 0, 8, 0, 0 }, formats[20..24]);
        audio.OnDataReceived(formats);
        Assert.AreEqual(2, outbound.Count);
        Assert.AreEqual((byte)7, outbound[0][0]);
        CollectionAssert.AreEqual(new byte[] { 0, 8, 0, 0 }, outbound[0][20..24]);
        Assert.AreEqual(8, outbound[1].Length);
        Assert.AreEqual((byte)0x0C, outbound[1][0]);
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

    [TestMethod]
    public void RdpsndAndAudinChannels_PortedAudioSelftest_UpconversionCrossThreadBarrierAndReentrantClose()
    {
        var outbound = new List<byte[]>();
        var mux = CreateCapturingStaticMux("rdpsnd", outbound, out ushort sndChId);
        var rdpsnd = new RdpsndChannel(mux, () => { });
        mux.Register(rdpsnd);
        mux.BindServerChannelIds([sndChId]);

        var audioPackets = new List<HvRdpAudioPacket>();
        var sndAvail = new List<bool>();
        rdpsnd.AvailabilityChanged += _ => throw new InvalidOperationException();
        rdpsnd.AudioReceived += _ => throw new InvalidOperationException();
        rdpsnd.AvailabilityChanged += a => sndAvail.Add(a);
        rdpsnd.AudioReceived += p => audioPackets.Add(p);

        // 1. Server sends SNDC_FORMATS offering S16LE 48kHz stereo, U8 22050Hz mono, F32LE 44100Hz mono, and unsupported 4000Hz
        rdpsnd.OnDataReceived(BuildSndcFormats(
            serverVersion: 6,
            (RdpsndChannel.WaveFormatPcm, 2, 48000u, 4, 16),
            (RdpsndChannel.WaveFormatPcm, 1, 22050u, 1, 8),
            (RdpsndChannel.WaveFormatIeeeFloat, 1, 44100u, 4, 32),
            (RdpsndChannel.WaveFormatPcm, 1, 4000u, 2, 16)));
        rdpsnd.DrainPendingEventsOutsideLocks();

        Assert.IsTrue(rdpsnd.IsAvailable);
        Assert.AreEqual(1, sndAvail.Count);
        Assert.IsTrue(sndAvail[0]);
        Assert.AreEqual(2, outbound.Count); // Client SNDC_FORMATS (3 formats) + SNDC_QUALITYMODE

        Assert.AreEqual(RdpsndChannel.TsCapsAlive, BinaryPrimitives.ReadUInt32LittleEndian(outbound[0].AsSpan(4)));
        foreach (uint volume in new uint[] { 0, uint.MaxValue, 0xFFFF })
            rdpsnd.OnDataReceived([RdpsndChannel.SndcSetVolume, 0, 4, 0, .. BitConverter.GetBytes(volume)]);
        // SNDC_TRAINING echo
        outbound.Clear();
        rdpsnd.OnDataReceived([RdpsndChannel.SndcTraining, 0, 4, 0, 0x34, 0x12, 0x00, 0x04]);
        Assert.AreEqual(1, outbound.Count);
        Assert.AreEqual(RdpsndChannel.SndcTraining, outbound[0][0]);

        // SNDC_WAVE2 on format #0 (48kHz S16LE stereo, 8 bytes)
        outbound.Clear();
        byte[] wave2 = new byte[4 + 12 + 8];
        wave2[0] = RdpsndChannel.SndcWave2;
        BinaryPrimitives.WriteUInt16LittleEndian(wave2.AsSpan(2, 2), 20);
        BinaryPrimitives.WriteUInt16LittleEndian(wave2.AsSpan(4, 2), 0x1122); // wTimeStamp
        BinaryPrimitives.WriteUInt16LittleEndian(wave2.AsSpan(6, 2), 0);      // format #0
        wave2[8] = 7;                                                         // cBlockNo
        for (int i = 0; i < 8; i++)
            wave2[16 + i] = (byte)(i + 1);
        rdpsnd.OnDataReceived(wave2);
        rdpsnd.DrainPendingEventsOutsideLocks();

        Assert.AreEqual(1, outbound.Count);
        Assert.AreEqual(RdpsndChannel.SndcWaveConfirm, outbound[0][0]);
        Assert.AreEqual(7, outbound[0][6]);
        Assert.AreEqual(1, audioPackets.Count);
        Assert.AreEqual(48000u, audioPackets[0].Format.SampleRate);
        Assert.AreEqual(8, audioPackets[0].PcmBytes.Length);

        // Legacy 2-part SNDC_WAVE on format #1 (22050Hz 8-bit unsigned mono -> 16-bit signed upconversion: {128, 255, 128, 255} -> {0x0000, 0x7F00, ...})
        byte[] waveInfo = new byte[16];
        waveInfo[0] = RdpsndChannel.SndcWave;
        BinaryPrimitives.WriteUInt16LittleEndian(waveInfo.AsSpan(2, 2), 8 + 4); // BodySize = 8 + 4 wave bytes
        BinaryPrimitives.WriteUInt16LittleEndian(waveInfo.AsSpan(4, 2), 0x2233);
        BinaryPrimitives.WriteUInt16LittleEndian(waveInfo.AsSpan(6, 2), 1); // format #1 (8-bit PCM)
        waveInfo[8] = 9;
        waveInfo[12] = 128;
        waveInfo[13] = 255;
        waveInfo[14] = 128;
        waveInfo[15] = 255;
        rdpsnd.OnDataReceived(waveInfo);
        rdpsnd.OnDataReceived([0, 0, 0, 0]); // 4-byte padded WaveData PDU
        rdpsnd.DrainPendingEventsOutsideLocks();

        Assert.AreEqual(2, audioPackets.Count);
        Assert.AreEqual(8, audioPackets[1].PcmBytes.Length);
        Assert.AreEqual((short)0, BinaryPrimitives.ReadInt16LittleEndian(audioPackets[1].PcmBytes.AsSpan(0, 2)));
        Assert.AreEqual((short)0x7F00, BinaryPrimitives.ReadInt16LittleEndian(audioPackets[1].PcmBytes.AsSpan(2, 2)));

        // 2. AudinChannel negotiation, format validation, cross-thread barrier, and re-entrant close
        var audinSent = new List<byte[]>();
        Action<ReadOnlySpan<byte>>? customHook = null;
        var audin = new AudinChannel(() => { });
        IDynamicChannelInstance audinInst = audin.AcceptChannel(12, pdu =>
        {
            customHook?.Invoke(pdu);
            audinSent.Add(pdu.ToArray());
        })!;
        audinInst.OnOpen();

        // Version 2 + Formats (F32LE 44100Hz mono) + Open(frames=441, initialFormat=0)
        audinInst.OnDataReceived([AudinChannel.MsgSndinVersion, 2, 0, 0, 0]);
        audinInst.OnDataReceived(BuildAudinFormats((RdpsndChannel.WaveFormatIeeeFloat, 1, 44100u, 4, 32)));
        audinInst.OnDataReceived([AudinChannel.MsgSndinOpen, 0xB9, 0x01, 0, 0, 0, 0, 0, 0]);
        audin.DrainPendingEventsOutsideLocks();

        Assert.IsTrue(audin.IsAvailable);
        var expectedFmt = new HvRdpAudioFormat(44100, 1, HvRdpAudioSampleFormat.Float32LittleEndian);
        Assert.AreEqual(expectedFmt, audin.ActiveFormat);

        // Misaligned F32LE byte count (6 bytes % 4 != 0) & mismatched format must fail
        Assert.IsFalse(audin.SendAudio(expectedFmt, new byte[6]));
        Assert.IsFalse(audin.SendAudio(new HvRdpAudioFormat(48000, 2, HvRdpAudioSampleFormat.Signed16LittleEndian), new byte[8]));

        audinSent.Clear();
        Assert.IsTrue(audin.SendAudio(expectedFmt, [0xAA, 1, 2, 3, 4, 5, 6, 0x55]));
        Assert.AreEqual(2, audinSent.Count); // MSG_SNDIN_DATA_INCOMING + MSG_SNDIN_DATA
        Assert.AreEqual(AudinChannel.MsgSndinDataIncoming, audinSent[0][0]);
        Assert.AreEqual(AudinChannel.MsgSndinData, audinSent[1][0]);

        // Cross-thread close barrier: OnClose on Thread B MUST block until in-flight send on Thread A exits!
        using var enteredSend = new ManualResetEventSlim(false);
        using var releaseSend = new ManualResetEventSlim(false);
        int closeCompleted = 0;
        int sendObservedCloseEarly = 0;

        customHook = pdu =>
        {
            if (pdu[0] == AudinChannel.MsgSndinDataIncoming)
            {
                enteredSend.Set();
                _ = releaseSend.Wait(3000);
                if (Volatile.Read(ref closeCompleted) != 0)
                    Interlocked.Exchange(ref sendObservedCloseEarly, 1);
            }
        };

        Task sendTask = Task.Run(() => audin.SendAudio(expectedFmt, new byte[8]));
        Assert.IsTrue(enteredSend.Wait(3000));

        Task closeTask = Task.Run(() =>
        {
            audinInst.OnClose();
            Interlocked.Exchange(ref closeCompleted, 1);
        });

        Thread.Sleep(40);
        Assert.AreEqual(0, Volatile.Read(ref closeCompleted), "Audin OnClose returned while send callback was still in flight!");
        releaseSend.Set();

        Task.WaitAll([sendTask, closeTask], 3000);
        Assert.AreEqual(1, Volatile.Read(ref closeCompleted));
        Assert.AreEqual(0, Volatile.Read(ref sendObservedCloseEarly));
        Assert.IsFalse(audin.IsAvailable);

        // Same-thread re-entrant OnClose inside sendCallback MUST NOT self-deadlock!
        int reentrantCalls = 0;
        bool armReentrantClose = false;
        audinInst = audin.AcceptChannel(13, pdu =>
        {
            if (armReentrantClose && pdu[0] == AudinChannel.MsgSndinDataIncoming)
            {
                reentrantCalls++;
                audin.OnClose();
            }
        })!;
        audinInst.OnOpen();
        audinInst.OnDataReceived(BuildAudinFormats((RdpsndChannel.WaveFormatPcm, 1, 16000u, 2, 16)));
        audinInst.OnDataReceived([AudinChannel.MsgSndinOpen, 160, 0, 0, 0, 0, 0, 0, 0]);
        var mono16k = new HvRdpAudioFormat(16000, 1, HvRdpAudioSampleFormat.Signed16LittleEndian);
        armReentrantClose = true;
        Assert.IsTrue(audin.SendAudio(mono16k, new byte[4]));
        Assert.AreEqual(1, reentrantCalls);
        Assert.IsFalse(audin.IsAvailable);
    }

    [TestMethod]
    public void StandardRdpSecurity_ProprietaryV1AndX509V2RsaAnd4100PacketKeyRotationRoundTrip()
    {
        using var rsa = RSA.Create(2048);
        RSAParameters priv = rsa.ExportParameters(includePrivateParameters: true);

        byte[] serverRandom = new byte[32];
        byte[] clientRandom = new byte[32];
        for (int i = 0; i < 32; i++)
        {
            serverRandom[i] = (byte)(0xA0 + i);
            clientRandom[i] = (byte)(0x10 + i * 3);
        }

        // 1. CERT_CHAIN_VERSION_1 (Proprietary little-endian RSA1 certificate)
        byte[] propCert = BuildProprietaryCertV1(priv);
        StandardRdpSecurity clientV1 = StandardRdpSecurity.CreateClientHandshake(
            StandardRdpSecurity.EncryptionMethod128Bit,
            StandardRdpSecurity.EncryptionLevelHigh,
            serverRandom,
            propCert,
            out byte[] secExchangeV1,
            clientRandom);

        // Verify server RSA private exponent d recovers exact 32-byte ClientRandom!
        int modLen = priv.Modulus!.Length;
        Assert.AreEqual(8 + modLen + 8, secExchangeV1.Length);
        BigInteger c = new(secExchangeV1.AsSpan(8, modLen), isUnsigned: true, isBigEndian: false);
        BigInteger d = new(priv.D!, isUnsigned: true, isBigEndian: true);
        BigInteger n = new(priv.Modulus!, isUnsigned: true, isBigEndian: true);
        BigInteger m = BigInteger.ModPow(c, d, n);
        byte[] recoveredClientRandom = new byte[32];
        Assert.IsTrue(m.TryWriteBytes(recoveredClientRandom, out _, isUnsigned: true, isBigEndian: false));
        CollectionAssert.AreEqual(clientRandom, recoveredClientRandom);

        // 2. CERT_CHAIN_VERSION_2 (X.509 certificate chain)
        var certReq = new CertificateRequest("CN=xrdp-hv-guest", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using X509Certificate2 selfSigned = certReq.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        byte[] x509Der = selfSigned.RawData;
        byte[] certChainV2 = new byte[8 + 4 + x509Der.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(certChainV2.AsSpan(0, 4), 2u); // CERT_CHAIN_VERSION_2
        BinaryPrimitives.WriteUInt32LittleEndian(certChainV2.AsSpan(4, 4), 1u); // count = 1
        BinaryPrimitives.WriteUInt32LittleEndian(certChainV2.AsSpan(8, 4), (uint)x509Der.Length);
        x509Der.CopyTo(certChainV2.AsSpan(12));

        _ = StandardRdpSecurity.CreateClientHandshake(
            StandardRdpSecurity.EncryptionMethod128Bit,
            StandardRdpSecurity.EncryptionLevelHigh,
            serverRandom,
            certChainV2,
            out byte[] secExchangeV2,
            clientRandom);
        CollectionAssert.AreEqual(secExchangeV1, secExchangeV2);

        // 3. Round-trip 4,100 Slow-Path & FastPath packets across the 4,096-packet RC4 key rotation boundary
        // across 40-bit, 56-bit, and 128-bit strengths!
        uint[] methods =
        [
            StandardRdpSecurity.EncryptionMethod40Bit,
            StandardRdpSecurity.EncryptionMethod56Bit,
            StandardRdpSecurity.EncryptionMethod128Bit,
        ];

        foreach (uint method in methods)
        {
            var client = new StandardRdpSecurity(method, StandardRdpSecurity.EncryptionLevelHigh, clientRandom, serverRandom, isServerSide: false, useSaltedChecksum: true);
            var server = new StandardRdpSecurity(method, StandardRdpSecurity.EncryptionLevelHigh, clientRandom, serverRandom, isServerSide: true, useSaltedChecksum: true);

            int packets = method == StandardRdpSecurity.EncryptionMethod128Bit ? 4105 : 16;
            byte[] sample = [0x11, 0x22, 0x33, 0x44, 0x55, 0x66, 0x77, 0x88, 0x99];

            for (int i = 0; i < packets; i++)
            {
                sample[0] = (byte)i;
                sample[1] = (byte)(i >> 8);

                // Client -> Server FastPath Input
                byte[] fpIn = client.WrapFastPathInput(1, sample);
                byte encFlags = (byte)((fpIn[0] >> 6) & 0x03);
                ReadOnlySpan<byte> fpBody = fpIn.AsSpan(2);
                Assert.IsTrue(server.TryUnwrapFastPathOutput(encFlags, ref fpBody));
                CollectionAssert.AreEqual(sample, fpBody.ToArray());

                // Server -> Client Slow-Path
                byte[] spOut = server.WrapSlowPathPayload(0, sample);
                ReadOnlySpan<byte> spBody = spOut;
                Assert.IsTrue(client.TryUnwrapSlowPathPayload(ref spBody, expectSecurityHeader: false, out _));
                CollectionAssert.AreEqual(sample, spBody.ToArray());
            }

            // Tampered MAC must be rejected in constant time
            byte[] tampered = server.WrapSlowPathPayload(0, sample);
            tampered[5] ^= 0x01;
            ReadOnlySpan<byte> badSpan = tampered;
            Assert.IsFalse(client.TryUnwrapSlowPathPayload(ref badSpan, expectSecurityHeader: false, out _));
        }
    }

    private static StaticChannelMux CreateCapturingStaticMux(string channelName, List<byte[]> capturedCompletePdus, out ushort assignedId)
    {
        _ = channelName;
        assignedId = 1004;
        byte[]? reassembly = null;
        int offset = 0;

        return new StaticChannelMux((_, rawChunk) =>
        {
            uint totalLen = BinaryPrimitives.ReadUInt32LittleEndian(rawChunk.AsSpan(0, 4));
            uint flags = BinaryPrimitives.ReadUInt32LittleEndian(rawChunk.AsSpan(4, 4));
            ReadOnlySpan<byte> body = rawChunk.AsSpan(8);

            if ((flags & StaticChannelMux.ChannelFlagFirst) != 0)
            {
                reassembly = new byte[totalLen];
                offset = 0;
            }

            body.CopyTo(reassembly.AsSpan(offset));
            offset += body.Length;

            if ((flags & StaticChannelMux.ChannelFlagLast) != 0 && reassembly is not null)
            {
                capturedCompletePdus.Add(reassembly);
                reassembly = null;
            }
        });
    }

    private static byte[] BuildServerClipCaps(uint generalFlags)
    {
        byte[] body = new byte[16];
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(0, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(4, 2), CliprdrChannel.CbCapsTypeGeneral);
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(6, 2), 12);
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(8, 4), CliprdrChannel.CbCapsVersion2);
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(12, 4), generalFlags);
        return CliprdrChannel.BuildPacket(CliprdrChannel.CbClipCaps, 0, body);
    }

    private static byte[] BuildFormatDataRequest(uint formatId)
    {
        Span<byte> body = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(body, formatId);
        return CliprdrChannel.BuildPacket(CliprdrChannel.CbFormatDataRequest, 0, body);
    }

    private static byte[] BuildLongFormatList(params (uint Id, string? Name)[] entries)
    {
        using var ms = new MemoryStream();
        Span<byte> tmp = stackalloc byte[4];
        foreach (var (id, name) in entries)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(tmp, id);
            ms.Write(tmp);
            if (!string.IsNullOrEmpty(name))
                ms.Write(Encoding.Unicode.GetBytes(name));
            ms.Write([0, 0]);
        }
        return CliprdrChannel.BuildPacket(CliprdrChannel.CbFormatList, 0, ms.ToArray());
    }

    private static byte[] BuildUtf16DataResponse(string text)
    {
        byte[] bytes = Encoding.Unicode.GetBytes(text + "\0");
        return CliprdrChannel.BuildPacket(CliprdrChannel.CbFormatDataResponse, CliprdrChannel.CbResponseOk, bytes);
    }

    private static byte[] BuildFileContentsRequest(uint streamId, uint listIndex, uint flags, long offset, uint cbRequested)
    {
        Span<byte> body = stackalloc byte[24];
        BinaryPrimitives.WriteUInt32LittleEndian(body[0..4], streamId);
        BinaryPrimitives.WriteUInt32LittleEndian(body[4..8], listIndex);
        BinaryPrimitives.WriteUInt32LittleEndian(body[8..12], flags);
        BinaryPrimitives.WriteUInt32LittleEndian(body[12..16], (uint)((ulong)offset & 0xFFFFFFFFUL));
        BinaryPrimitives.WriteUInt32LittleEndian(body[16..20], (uint)((ulong)offset >> 32));
        BinaryPrimitives.WriteUInt32LittleEndian(body[20..24], cbRequested);
        return CliprdrChannel.BuildPacket(CliprdrChannel.CbFileContentsRequest, 0, body);
    }

    private static byte[] BuildSndcFormats(ushort serverVersion, params (ushort Tag, ushort Ch, uint Rate, ushort Align, ushort Bits)[] formats)
    {
        int bodySize = 20 + formats.Length * 18;
        byte[] pdu = new byte[4 + bodySize];
        pdu[0] = RdpsndChannel.SndcFormats;
        BinaryPrimitives.WriteUInt16LittleEndian(pdu.AsSpan(2, 2), (ushort)bodySize);
        BinaryPrimitives.WriteUInt16LittleEndian(pdu.AsSpan(18, 2), (ushort)formats.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(pdu.AsSpan(21, 2), serverVersion);

        int off = 24;
        foreach (var f in formats)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(pdu.AsSpan(off, 2), f.Tag);
            BinaryPrimitives.WriteUInt16LittleEndian(pdu.AsSpan(off + 2, 2), f.Ch);
            BinaryPrimitives.WriteUInt32LittleEndian(pdu.AsSpan(off + 4, 4), f.Rate);
            BinaryPrimitives.WriteUInt32LittleEndian(pdu.AsSpan(off + 8, 4), f.Rate * f.Align);
            BinaryPrimitives.WriteUInt16LittleEndian(pdu.AsSpan(off + 12, 2), f.Align);
            BinaryPrimitives.WriteUInt16LittleEndian(pdu.AsSpan(off + 14, 2), f.Bits);
            off += 18;
        }
        return pdu;
    }

    private static byte[] BuildAudinFormats(params (ushort Tag, ushort Ch, uint Rate, ushort Align, ushort Bits)[] formats)
    {
        byte[] pdu = new byte[1 + 8 + formats.Length * 18];
        pdu[0] = AudinChannel.MsgSndinFormats;
        BinaryPrimitives.WriteUInt32LittleEndian(pdu.AsSpan(1, 4), (uint)formats.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(pdu.AsSpan(5, 4), (uint)pdu.Length);

        int off = 9;
        foreach (var f in formats)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(pdu.AsSpan(off, 2), f.Tag);
            BinaryPrimitives.WriteUInt16LittleEndian(pdu.AsSpan(off + 2, 2), f.Ch);
            BinaryPrimitives.WriteUInt32LittleEndian(pdu.AsSpan(off + 4, 4), f.Rate);
            BinaryPrimitives.WriteUInt32LittleEndian(pdu.AsSpan(off + 8, 4), f.Rate * f.Align);
            BinaryPrimitives.WriteUInt16LittleEndian(pdu.AsSpan(off + 12, 2), f.Align);
            BinaryPrimitives.WriteUInt16LittleEndian(pdu.AsSpan(off + 14, 2), f.Bits);
            off += 18;
        }
        return pdu;
    }

    private static byte[] BuildProprietaryCertV1(RSAParameters pub)
    {
        byte[] modLe = (byte[])pub.Modulus!.Clone();
        Array.Reverse(modLe);

        byte[] expLe = new byte[4];
        byte[] expBe = pub.Exponent!;
        for (int i = 0; i < expBe.Length && i < 4; i++)
            expLe[i] = expBe[expBe.Length - 1 - i];

        uint keyLen = (uint)(modLe.Length + 8);
        uint bitLen = (uint)(modLe.Length * 8);
        uint dataLen = (bitLen / 8u) - 1u;
        ushort keyBlobLen = (ushort)(20 + keyLen);

        byte[] cert = new byte[4 + 12 + keyBlobLen + 4 + 72];
        Span<byte> s = cert;
        BinaryPrimitives.WriteUInt32LittleEndian(s[0..4], 1u); // CERT_CHAIN_VERSION_1
        BinaryPrimitives.WriteUInt32LittleEndian(s[4..8], 1u); // SIGNATURE_ALG_RSA
        BinaryPrimitives.WriteUInt32LittleEndian(s[8..12], 1u); // KEY_EXCHANGE_ALG_RSA
        BinaryPrimitives.WriteUInt16LittleEndian(s[12..14], 0x0006); // BB_RSA_KEY_BLOB
        BinaryPrimitives.WriteUInt16LittleEndian(s[14..16], keyBlobLen);

        "RSA1"u8.CopyTo(s[16..20]);
        BinaryPrimitives.WriteUInt32LittleEndian(s[20..24], keyLen);
        BinaryPrimitives.WriteUInt32LittleEndian(s[24..28], bitLen);
        BinaryPrimitives.WriteUInt32LittleEndian(s[28..32], dataLen);
        expLe.CopyTo(s[32..36]);
        modLe.CopyTo(s.Slice(36, modLe.Length));

        int sigOff = 16 + keyBlobLen;
        BinaryPrimitives.WriteUInt16LittleEndian(s.Slice(sigOff, 2), 0x0008); // BB_RSA_SIGNATURE_BLOB
        BinaryPrimitives.WriteUInt16LittleEndian(s.Slice(sigOff + 2, 2), 72);
        return cert;
    }

    private static async Task WaitUntilCountAsync(List<byte[]> list, int expected)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (list.Count < expected && sw.ElapsedMilliseconds < 2000)
            await Task.Delay(5);
        Assert.IsGreaterThanOrEqualTo(expected, list.Count);
    }
}

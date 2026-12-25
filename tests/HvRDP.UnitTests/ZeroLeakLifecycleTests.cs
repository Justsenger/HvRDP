using System.Buffers.Binary;
using System.Diagnostics;
using System.Threading.Channels;
using HvRDP.Channels;
using HvRDP.Graphics.D3D11;
using HvRDP.Memory;
using HvRDP.Protocol;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace HvRDP.UnitTests;

internal static class OfflineTestProcess
{
    // Set before the test platform is constructed. A delayed telemetry upload otherwise
    // initializes compression, sockets and TLS in the middle of process handle sampling.
    [System.Runtime.CompilerServices.ModuleInitializer]
    internal static void Initialize() => Environment.SetEnvironmentVariable("TESTINGPLATFORM_TELEMETRY_OPTOUT", "1");
}

public sealed partial class ReviewFixesAndAutoDetectTests
{
    private sealed class QualityTap : IHvRdpPacketTap
    {
        internal readonly Channel<byte[]> Offers = Channel.CreateUnbounded<byte[]>();
        public void OnFrameCommitted(long sequence, int width, int height, ReadOnlySpan<byte> pixels) { }
        public void OnPacket(HvRdpPacketDirection direction, HvRdpPacketLayer layer, string tag, ReadOnlySpan<byte> p)
        {
            if (direction == HvRdpPacketDirection.Outbound && tag == RdpgfxChannel.DvcChannelName && p[0] == 0x12)
                Offers.Writer.TryWrite(p.ToArray());
        }
    }

    [TestMethod, DoNotParallelize]
    public async Task ZeroLeakLifecycle()
    {
        using var process = Process.GetCurrentProcess();
        var handles = new List<int>();
        var threads = new List<int>();
        var modules = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var additions = new List<string>();
        for (int i = -14; i <= 200; i++)
        {
            await OneLifetime();
            Assert.AreEqual(0L, FrameLeasePool.ActiveLeases);
            Assert.AreEqual(0L, FrameLeasePool.ActiveUnmanagedAllocations);
            Assert.AreEqual(0L, FrameLeasePool.TotalAllocatedUnmanagedBytes);
            Assert.AreEqual(0, SharedTexturePool.LiveSlots);
            if (i % 20 != 0) continue;
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            process.Refresh();
            foreach (ProcessModule module in process.Modules)
            {
                if (modules.Add(module.ModuleName) && i > 0) additions.Add($"{i}:{module.ModuleName}");
                module.Dispose();
            }
            if (i > 0)
            {
                threads.Add(process.Threads.Count);
                handles.Add(process.HandleCount);
            }
        }
        string series = string.Join(", ", handles);
        Console.WriteLine($"Handles at 20-round intervals: {series}");
        Console.WriteLine($"Threads: {string.Join(", ", threads)}. Newly loaded modules: {string.Join(", ", additions)}");
        // Process-wide CLR workers may retire. Bound upward drift and the fitted slope independently.
        double slope = handles.Select((count, i) => (i - 4.5) * count).Sum() / (82.5 * 20);
        Assert.IsTrue(handles[^1] - handles[0] <= 4 && slope <= 0.04, series);
    }

    private static async Task OneLifetime()
    {
        using var pipe = new AsyncPipeStream();
        using var replacementPipe = new AsyncPipeStream();
        int attempts = 0;
        var tap = new QualityTap();
        await using var session = new HvRdpSession(new()
        {
            VmId = Guid.NewGuid(), EnhancedMode = true, Width = 320, Height = 240,
            RedirectFileClipboard = true, PacketTap = tap
        });
        var gfx = session.EnsureGfxPipeline()!;
        int disconnects = 0;
        session.Disconnected += _ => Interlocked.Increment(ref disconnects);
        var ready = Channel.CreateUnbounded<bool>();
        using var sub = session.SubscribeGpuFrames(() => ready.Writer.TryWrite(true), out var reader);
        session.StartCore(() => (++attempts == 1 ? pipe : replacementPipe, Stream.Null));
        Handshake(pipe, 1004, 320, 240);
        pipe.Enqueue(BuildDrdynvcCreateRequestTpkt(User, 1004, 1, RdpgfxChannel.DvcChannelName));
        void Confirm() => pipe.Enqueue(BuildDrdynvcZgfxUncompressedTpkt(User, 1004, 1,
            BuildRdpgfxCapsConfirmPdu(RdpgfxCapVersions.V106, RdpgfxCapsFlags.AvcDisabled)));
        Confirm();
        pipe.Enqueue(BuildDrdynvcCreateRequestTpkt(User, 1004, 2, DispChannel.DvcChannelName));
        pipe.Enqueue(WrapStaticChannelSingleChunkTpkt(User, 1004, [0x30,2, 5,0,0,0, 20,0,0,0, 16,0,0,0, 0,32,0,0, 0,32,0,0]));
        SendSolidFrame(pipe, 1004, 320, 240, 73);
        await ready.Reader.ReadAsync().AsTask().WaitAsync(Deadline);
        using (var frame = reader.TakeLatest())
        {
            Assert.IsNotNull(frame);
            M2D3D11AndRdpgfxTests.VerifySharedGpuTexturePixels(frame, (pixels, _) => Assert.AreEqual((byte)73, pixels[0]));
        }
        Assert.IsTrue(session.Input.SendPointer(10, 10, HvRdpPointerButton.XButton1, true));
        Assert.IsTrue(session.Input.SendPointer(10, 10, HvRdpPointerButton.XButton1));
        Assert.IsTrue(session.Input.SendRelativePointer(0, 0, HvRdpPointerButton.XButton2, true));
        Assert.IsTrue(session.Input.SendPointer(10, 10, wheel: -120));
        Assert.IsTrue(session.Input.SendRelativePointer(1, 2, horizontalWheel: 120));
        Assert.IsTrue(session.Input.RequestResize(400, 300));
        var first = await tap.Offers.Reader.ReadAsync().AsTask().WaitAsync(Deadline);
        Assert.IsTrue(session.SetQualityMode(HvRdpQualityMode.Quality));
        Handshake(replacementPipe, 1004, 400, 300);
        replacementPipe.Enqueue(BuildDrdynvcCreateRequestTpkt(User, 1004, 1, RdpgfxChannel.DvcChannelName));
        var replacement = await tap.Offers.Reader.ReadAsync().AsTask().WaitAsync(Deadline);
        if (gfx.CanDecodeH264) Assert.IsFalse(first.SequenceEqual(replacement));
        Assert.AreEqual(HvRdpQualityMode.Quality, session.QualityMode);
        using (var held = session.CaptureFrame()) Assert.AreEqual((byte)73, held!.Pixels[0]);
        Assert.AreEqual(2, attempts);
        replacementPipe.Enqueue(BuildDrdynvcZgfxUncompressedTpkt(User, 1004, 1,
            BuildRdpgfxCapsConfirmPdu(RdpgfxCapVersions.V106, RdpgfxCapsFlags.AvcDisabled)));
        SendSolidFrame(replacementPipe, 1004, 400, 300, 74);
        await ready.Reader.ReadAsync().AsTask().WaitAsync(Deadline);
        using (var resized = reader.TakeLatest()) Assert.AreEqual(400, resized?.Width);
        Assert.AreEqual(0, disconnects);

        Assert.IsTrue(gfx.ResetGraphics(64, 64, 200));
        Assert.IsTrue(gfx.CreateSurface(0, 64, 64, GfxSurfacePixelFormat.Xrgb8888));
        gfx.MapSurfaceToOutput(0, 0, 0, 200);
        var full = new HvRdpRect(0, 0, 64, 64);
        if (gfx.CanDecodeH264)
        {
            gfx.StartFrame(2, 2);
            gfx.WireToSurfaceAvc420(0, [full], M2D3D11AndRdpgfxTests.H264Idr1);
            gfx.EndFrame(2, 210);
        }
        byte[] ns = new byte[20 + 3 * 4096];
        for (int plane = 0; plane < 3; plane++)
            BinaryPrimitives.WriteInt32LittleEndian(ns.AsSpan(plane * 4), 4096);
        ns[16] = 3;
        ns.AsSpan(20, 4096).Fill(100);
        gfx.StartFrame(3, 3);
        gfx.WireToSurfaceSoftwareCodec(0, RdpgfxCodecIds.NsCodec, GfxSurfacePixelFormat.Xrgb8888, full, ns);
        gfx.EndFrame(3, 220);
        Assert.AreNotEqual(0u, session.ObservedGfxCodecMask & RdpgfxObservedCodecBits.NsCodec);
        var channels = new M4ChannelsAndSecurityTests();
        await channels.ClipboardGolden();
        channels.AudioWrapGolden();
        channels.RdpsndAndAudinChannels_PortedAudioSelftest_UpconversionCrossThreadBarrierAndReentrantClose();
        sub.Dispose();
        await session.DisposeAsync();
        Assert.AreEqual(1, disconnects);
        Assert.AreEqual(0u, gfx.DeviceRefsAfterRelease);
    }

    [TestMethod]
    public async Task RandomizedQualitySequenceRetainsEveryLastFrame()
    {
        var connections = Channel.CreateUnbounded<AsyncPipeStream>();
        var tap = new QualityTap();
        await using var session = new HvRdpSession(new()
        {
            VmId = Guid.NewGuid(), EnhancedMode = true, ForceSoftwareRendering = true, PacketTap = tap,
            Width = 320, Height = 240, Quality = HvRdpQualityMode.Balanced
        });
        var frames = Channel.CreateUnbounded<byte>();
        session.FrameReceived += f => frames.Writer.TryWrite(f.Pixels[0]);
        int disconnects = 0;
        session.Disconnected += _ => disconnects++;
        session.StartCore(() =>
        {
            var connection = new AsyncPipeStream();
            connections.Writer.TryWrite(connection);
            return (connection, Stream.Null);
        });
        var random = new Random(26100);
        var modes = Enum.GetValues<HvRdpQualityMode>();
        for (byte i = 1; i <= 40; i++)
        {
            if (i > 1)
            {
                Assert.IsFalse(session.SetQualityMode((HvRdpQualityMode)127));
                var next = modes.Where(m => m != session.QualityMode).ToArray();
                Assert.IsTrue(session.SetQualityMode(next[random.Next(next.Length)]));
                Assert.IsTrue(session.SetQualityMode(session.QualityMode));
            }
            var pipe = await connections.Reader.ReadAsync().AsTask().WaitAsync(Deadline);
            Assert.IsFalse(tap.Offers.Reader.TryPeek(out _));
            Handshake(pipe, 1004, 320, 240);
            pipe.Enqueue(BuildDrdynvcCreateRequestTpkt(User, 1004, 1, RdpgfxChannel.DvcChannelName));
            await tap.Offers.Reader.ReadAsync().AsTask().WaitAsync(Deadline);
            if (i > 1)
            {
                using var frame = session.CaptureFrame();
                Assert.AreEqual((byte)(i - 1), frame!.Pixels[0]);
            }
            pipe.Enqueue(BuildDrdynvcZgfxUncompressedTpkt(User, 1004, 1,
                BuildRdpgfxCapsConfirmPdu(RdpgfxCapVersions.V106, RdpgfxCapsFlags.AvcDisabled)));
            SendSolidFrame(pipe, 1004, 320, 240, i);
            Assert.AreEqual(i, await frames.Reader.ReadAsync().AsTask().WaitAsync(Deadline));
        }
        Assert.AreEqual(0, disconnects);
    }

    [TestMethod]
    public async Task QualityRehandshakeKeepsLastFrameAndEndpoints()
    {
        using var first = new AsyncPipeStream();
        using var second = new AsyncPipeStream();
        var tap = new DisplayTap();
        await using var session = new HvRdpSession(new()
        {
            VmId = Guid.NewGuid(), EnhancedMode = true, ForceSoftwareRendering = true, PacketTap = tap,
            Width = 320, Height = 240
        });
        int count = 0, connects = 0, disconnects = 0;
        var endpoints = (session.Clipboard, session.AudioInput, session.AudioOutput);
        var frames = Channel.CreateUnbounded<byte>();
        session.FrameReceived += f => frames.Writer.TryWrite(f.Pixels[0]);
        session.Connected += _ => connects++;
        session.Disconnected += _ => disconnects++;
        var restarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        session.StartCore(() =>
        {
            if (++count == 1) return (first, Stream.Null);
            restarted.TrySetResult();
            return (second, Stream.Null);
        });
        Handshake(first, 1004, 320, 240);
        OpenGraphics(first, 1004);
        SendSolidFrame(first, 1004, 320, 240, 37);
        Assert.AreEqual((byte)37, await frames.Reader.ReadAsync().AsTask().WaitAsync(Deadline));
        Assert.IsTrue(session.SetQualityMode(HvRdpQualityMode.FrameRate));
        await restarted.Task.WaitAsync(Deadline);
        using (var retained = session.CaptureFrame()) Assert.AreEqual((byte)37, retained!.Pixels[0]);
        Handshake(second, 1009, 320, 240);
        OpenGraphics(second, 1009);
        SendSolidFrame(second, 1009, 320, 240, 42);
        Assert.AreEqual((byte)42, await frames.Reader.ReadAsync().AsTask().WaitAsync(Deadline));
        Assert.AreEqual(endpoints, (session.Clipboard, session.AudioInput, session.AudioOutput));
        Assert.AreEqual(1, connects);
        Assert.AreEqual(0, disconnects);
    }
}

public sealed partial class M4ChannelsAndSecurityTests
{
    [TestMethod]
    public void RandomizedLongPlaybackClocksAndConfirmations()
    {
        var packets = new List<byte[]>();
        var mux = CreateCapturingStaticMux("rdpsnd", packets, out ushort id);
        var sound = new RdpsndChannel(mux, () => { });
        mux.Register(sound);
        mux.BindServerChannelIds([id]);
        long last = -1, expected = 60000;
        sound.AudioReceived += p => last = (long)p.Timestamp.TotalMilliseconds;
        sound.OnDataReceived(BuildSndcFormats(6, (1, 2, 48000, 4, 16)));
        var random = new Random(10586);
        for (int i = 0; i < 8192; ++i)
        {
            expected += random.Next(1, 245);
            ushort ts = unchecked((ushort)expected);
            byte block = unchecked((byte)i);
            sound.OnDataReceived([2, 0, 12, 0, (byte)ts, (byte)(ts >> 8), 0, 0, block, 0, 0, 0, 1, 2, 3, 4]);
            sound.OnDataReceived([0, 0, 0, 0]);
            sound.DrainPendingEventsOutsideLocks();
            Assert.AreEqual(expected, last);
            Assert.AreEqual(ts, BitConverter.ToUInt16(packets[^1], 4));
            Assert.AreEqual(block, packets[^1][6]);
        }
        mux.DisconnectAll();
    }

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
    public void AudioWrapGolden()
    {
        var packets = new List<byte[]>();
        var mux = CreateCapturingStaticMux("rdpsnd", packets, out ushort id);
        var snd = new RdpsndChannel(mux, () => { });
        mux.Register(snd);
        mux.BindServerChannelIds([id]);
        var stamps = new List<long>();
        snd.AudioReceived += p => stamps.Add((long)p.Timestamp.TotalMilliseconds);
        snd.OnDataReceived(BuildSndcFormats(6, (1, 2, 48000, 4, 16)));
        foreach (ushort ts in new ushort[] { 65530, 65535, 0, 5, 5, 4, 10 })
        {
            snd.OnDataReceived([2,0,12,0, (byte)ts,(byte)(ts >> 8),0,0,9,0,0,0,1,2,3,4]);
            snd.OnDataReceived([0,0,0,0]);
            snd.DrainPendingEventsOutsideLocks();
            CollectionAssert.AreEqual(new byte[] { 5,0,4,0,(byte)ts,(byte)(ts >> 8),9,0 }, packets[^1]);
        }
        CollectionAssert.AreEqual(new long[] { 65530,65535,65536,65541,65542,65543,65548 }, stamps);
        mux.DisconnectAll();
    }

    [TestMethod]
    public async Task ClipboardGolden()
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

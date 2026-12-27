using System.Buffers.Binary;
using System.Diagnostics;
using System.Threading.Channels;
using HvRDP.Channels;
using HvRDP.Graphics;
using HvRDP.Memory;

namespace HvRDP.Tests;

public sealed partial class AutoDetectAndEdgeCaseTests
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

    [TestMethod, DoNotParallelize, TestCategory("HardwareGpu")]
    public async Task RepeatedSessionLifecycle_ReleasesHandlesAndChannels()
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
            // Sample the process as soon as teardown returns, without forcing finalization.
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
        var gfx = session.Runtime.Graphics.EnsurePipeline()!;
        int disconnects = 0;
        session.Disconnected += _ => Interlocked.Increment(ref disconnects);
        var ready = Channel.CreateUnbounded<bool>();
        using var sub = session.SubscribeGpuFrames(() => ready.Writer.TryWrite(true), out var reader);
        session.Runtime.StartCore(() => (++attempts == 1 ? pipe : replacementPipe, Stream.Null));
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
            D3D11AndRdpgfxPipelineTests.VerifySharedGpuTexturePixels(frame, (pixels, _) => Assert.AreEqual((byte)73, pixels[0]));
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
            gfx.WireToSurfaceAvc420(0, [full], D3D11AndRdpgfxPipelineTests.H264Idr1);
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
        var channels = new ChannelAndCredSspTests();
        await channels.ClipboardFileLockLifecycleAndConcurrency();
        channels.AudioTimestampWraparoundAndConfirmation();
        channels.RdpsndAndAudinChannels_FormatConversionCrossThreadBarrierAndReentrantClose();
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
        session.Runtime.StartCore(() =>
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
        session.Runtime.StartCore(() =>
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

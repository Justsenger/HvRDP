using System.Buffers.Binary;
using System.Threading.Channels;
using HvRDP.Channels;
using HvRDP.Graphics;
using HvRDP.Memory;
using HvRDP.Protocol;

namespace HvRDP.Tests;

public sealed partial class AutoDetectAndEdgeCaseTests
{
    [TestMethod]
    public async Task GraphicsFailureDoesNotRetryAnAlreadyReducedDesktop()
    {
        using var pipe = new AsyncPipeStream();
        var tap = new DisplayTap();
        await using var session = new HvRdpSession(new()
        {
            VmId = Guid.NewGuid(), EnhancedMode = true, Width = 3840, Height = 2160,
            ForceSoftwareRendering = true, PacketTap = tap
        });
        var frame = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var done = new TaskCompletionSource<HvRdpDisconnectInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        int attempts = 0;
        session.FrameReceived += f => { if (f.Width == 2560) frame.TrySetResult(); };
        session.Disconnected += d => done.TrySetResult(d);
        session.Runtime.StartCore(() => { attempts++; return (pipe, Stream.Null); });
        Handshake(pipe, 1004, 3840, 2160);
        OpenGraphics(pipe, 1004);
        SendSolidFrame(pipe, 1004, 2560, 1440, 55);
        await frame.Task.WaitAsync(Deadline);
        pipe.Enqueue(ErrorInfo());
        pipe.Enqueue(BuildMcsDisconnectProviderUltimatumTpkt(1));
        pipe.Complete();
        var result = await done.Task.WaitAsync(Deadline);
        Assert.AreEqual(1, attempts);
        Assert.AreEqual(0x112fu, result.NativeSubCode);
    }

    [TestMethod]
    public async Task GraphicsFailureUsesUpdatedTargetDuringRetryHandshake()
    {
        using var first = new AsyncPipeStream();
        using var second = new AsyncPipeStream();
        var tap = new DisplayTap();
        await using var session = new HvRdpSession(new()
        {
            VmId = Guid.NewGuid(), EnhancedMode = true, Width = 3840, Height = 2160,
            ForceSoftwareRendering = true, PacketTap = tap
        });
        int attempts = 0;
        var reconnect = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        session.Runtime.StartCore(() =>
        {
            if (++attempts == 1) return (first, Stream.Null);
            reconnect.TrySetResult();
            return (second, Stream.Null);
        });
        Handshake(first, 1004, 3840, 2160);
        first.Enqueue(ErrorInfo());
        first.Complete();
        await reconnect.Task.WaitAsync(Deadline);
        Assert.IsTrue(session.Input.RequestResize(5120, 1440, 175));
        Handshake(second, 1009, 2560, 1440);
        OpenGraphics(second, 1009);
        var layout = await tap.Layouts.Reader.ReadAsync().AsTask().WaitAsync(Deadline);
        Assert.AreEqual((2560, 720, 175u), layout);
    }

    // Only the outer VMMS socket and authentication are replaced. Each stream
    // starts at X.224 and requires a new GCC request, license and activation.
    private static void Handshake(AsyncPipeStream pipe, ushort dvc, ushort width, ushort height, bool activate = true)
    {
        pipe.Enqueue([3,0,0,19, 14,0xd0,0,0,0x12,0x34,0, 2,15,8,0, 2,0,0,0]);
        byte[] blocks = [
            1,12,16,0, 4,0,8,0, 2,0,0,0, 8,0,0,0, // SC_CORE, skip channel join
            3,12,16,0, 0xeb,3,3,0, (byte)dvc,(byte)(dvc >> 8), 0xed,3,0xee,3,0,0
        ];
        byte[] gcc = [0,5,0,20,124,0,1, 46, 20,0,1,1,1, 0,1,0xc0,0, .. "McDn"u8, (byte)blocks.Length, .. blocks];
        byte[] response = [10,1,0, 2,1,1, 48,24, 2,1,34, 2,1,2, 2,1,0, 2,1,1, 2,1,0, 2,1,1, 2,1,127, 2,1,2,
            4,(byte)gcc.Length, .. gcc];
        pipe.Enqueue(TpktFastPathFramer.WrapX224DataTpkt([0x7f,102,(byte)response.Length, .. response]));
        pipe.Enqueue(TpktFastPathFramer.WrapX224DataTpkt([0x2e,0,0,6]));
        pipe.Enqueue(BuildMcsSendDataIndicationTpkt(User, Io, WrapBasicSec(RdpActivationAndPdu.SecLicensePkt,
            [0xff,3,16,0, 7,0,0,0, 0,0,0,0, 0,0,0,0])));
        if (activate)
            pipe.Enqueue(BuildMcsSendDataIndicationTpkt(User, Io, BuildMinimalDemandActivePdu(Share, width, height)));
    }

    private static void OpenGraphics(AsyncPipeStream pipe, ushort dvc)
    {
        pipe.Enqueue(BuildDrdynvcCreateRequestTpkt(User, dvc, 1, RdpgfxChannel.DvcChannelName));
        pipe.Enqueue(BuildDrdynvcZgfxUncompressedTpkt(User, dvc, 1, BuildRdpgfxCapsConfirmPdu(RdpgfxCapVersions.V100, RdpgfxCapsFlags.AvcDisabled)));
        pipe.Enqueue(BuildDrdynvcCreateRequestTpkt(User, dvc, 2, DispChannel.DvcChannelName));
        pipe.Enqueue(WrapStaticChannelSingleChunkTpkt(User, dvc, [0x30,2, 5,0,0,0, 20,0,0,0, 16,0,0,0, 0,32,0,0, 0,32,0,0]));
    }

    private static void SendSolidFrame(AsyncPipeStream pipe, ushort dvc, ushort width, ushort height, byte blue)
    {
        void Graphics(byte code, byte[] body)
        {
            byte[] pdu = [code,0,0,0, 0,0,0,0, .. body];
            BinaryPrimitives.WriteInt32LittleEndian(pdu.AsSpan(4), pdu.Length);
            pipe.Enqueue(BuildDrdynvcZgfxUncompressedTpkt(User, dvc, 1, pdu));
        }
        byte[] reset = new byte[332];
        BinaryPrimitives.WriteUInt32LittleEndian(reset, width);
        BinaryPrimitives.WriteUInt32LittleEndian(reset.AsSpan(4), height);
        reset[8] = 1;
        Graphics(14, reset);
        byte[] size = [(byte)width, (byte)(width >> 8), (byte)height, (byte)(height >> 8)];
        Graphics(9, [1,0, .. size, 0x20]);
        Graphics(15, [1,0,0,0, 0,0,0,0, 0,0,0,0]);
        Graphics(11, [0,0,0,0, 1,0,0,0]);
        Graphics(4, [1,0,blue,50,60,255,1,0, 0,0,0,0, .. size]);
        Graphics(12, [1,0,0,0]);
    }

    private static byte[] ErrorInfo(uint error = 0x112f) =>
        BuildMcsSendDataIndicationTpkt(User, Io, BuildServerShareDataPdu(Share, 0x2f, BitConverter.GetBytes(error)));

    [TestMethod]
    public async Task QualityAlwaysRehandshakesOncePerChangeAndRetainsFrames()
    {
        using var first = new AsyncPipeStream();
        using var second = new AsyncPipeStream();
        using var third = new AsyncPipeStream();
        using var fourth = new AsyncPipeStream();
        var tap = new QualityTap();
        await using var session = new HvRdpSession(new()
        {
            VmId = Guid.NewGuid(), EnhancedMode = true, ForceSoftwareRendering = true,
            Width = 320, Height = 240, Quality = HvRdpQualityMode.FrameRate, PacketTap = tap
        });
        var opens = Channel.CreateUnbounded<HvRdpQualityMode>();
        var frames = Channel.CreateUnbounded<byte>();
        int attempts = 0, connects = 0, dropped = 0;
        session.Connected += _ => connects++;
        session.Disconnected += _ => dropped++;
        session.FrameReceived += frame => frames.Writer.TryWrite(frame.Pixels[0]);
        session.Runtime.StartCore(() =>
        {
            opens.Writer.TryWrite(session.QualityMode);
            return (++attempts switch
            {
                1 => first, 2 => second, 3 => third, 4 => fourth, _ => throw new InvalidOperationException()
            }, Stream.Null);
        });

        async Task<byte[]> Open(AsyncPipeStream pipe, HvRdpQualityMode mode, byte color)
        {
            Assert.AreEqual(mode, await opens.Reader.ReadAsync().AsTask().WaitAsync(Deadline));
            if (color > 1)
            {
                using var retained = session.CaptureFrame();
                Assert.AreEqual((byte)(color - 1), retained!.Pixels[0]);
                Assert.IsFalse(tap.Offers.Reader.TryPeek(out _));
            }
            Handshake(pipe, 1004, 320, 240);
            pipe.Enqueue(BuildDrdynvcCreateRequestTpkt(User, 1004, 1, RdpgfxChannel.DvcChannelName));
            var offer = await tap.Offers.Reader.ReadAsync().AsTask().WaitAsync(Deadline);
            pipe.Enqueue(BuildDrdynvcZgfxUncompressedTpkt(User, 1004, 1,
                BuildRdpgfxCapsConfirmPdu(RdpgfxCapVersions.V115, RdpgfxCapsFlags.AvcDisabled)));
            SendSolidFrame(pipe, 1004, 320, 240, color);
            Assert.AreEqual(color, await frames.Reader.ReadAsync().AsTask().WaitAsync(Deadline));
            return offer;
        }

        await Open(first, HvRdpQualityMode.FrameRate, 1);
        Assert.IsTrue(session.SetQualityMode(HvRdpQualityMode.Balanced));
        await Open(second, HvRdpQualityMode.Balanced, 2);
        Assert.IsTrue(session.SetQualityMode(HvRdpQualityMode.Quality));
        await Open(third, HvRdpQualityMode.Quality, 3);
        Assert.IsTrue(session.SetQualityMode(HvRdpQualityMode.Quality));
        Assert.IsTrue(session.SetQualityMode(HvRdpQualityMode.FrameRate));
        await Open(fourth, HvRdpQualityMode.FrameRate, 4);
        Assert.IsFalse(tap.Offers.Reader.TryPeek(out _));
        Assert.AreEqual(1, connects);
        Assert.AreEqual(0, dropped);
        Assert.AreEqual(4, attempts);
    }

    private sealed class DisplayTap : IHvRdpPacketTap
    {
        public readonly Channel<(int, int, uint)> Layouts = Channel.CreateUnbounded<(int, int, uint)>();
        public readonly Channel<(int, int, uint)> Handshakes = Channel.CreateUnbounded<(int, int, uint)>();
        public readonly TaskCompletionSource ErrorSeen = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void OnFrameCommitted(long sequence, int width, int height, ReadOnlySpan<byte> pixels) { }

        public void OnPacket(HvRdpPacketDirection direction, HvRdpPacketLayer layer, string tag, ReadOnlySpan<byte> p)
        {
            if (tag == "SLOWPATH_IO" && p.Length >= 22 && p[14] == 0x2f)
                ErrorSeen.TrySetResult();
            if (direction != HvRdpPacketDirection.Outbound)
                return;
            if (tag == "MCS_CONNECT_INITIAL")
            {
                int start = p.IndexOf((ReadOnlySpan<byte>)[1,0xc0,234,0]);
                var core = p[start..];
                Handshakes.Writer.TryWrite((BitConverter.ToUInt16(core[8..]), BitConverter.ToUInt16(core[10..]),
                    BitConverter.ToUInt32(core[226..])));
            }
            if (tag == DispChannel.DvcChannelName)
                Layouts.Writer.TryWrite((BitConverter.ToInt32(p[28..]), BitConverter.ToInt32(p[32..]), BitConverter.ToUInt32(p[48..])));
        }
    }

    [TestMethod]
    public void ReconnectDiscardsRawWritesAndPreservesOnlyTheLatestQueuedResize()
    {
        using var queue = new OutboundQueue();
        Assert.IsTrue(queue.TryEnqueue(new() { Kind = OutboundItem.Operation.DisplayResize, Width = 3840, Height = 2160, Scale = 100 }));
        Assert.IsTrue(queue.TryEnqueue(new() { Kind = OutboundItem.Operation.DisplayResize, Width = 5120, Height = 1440, Scale = 175 }));
        Assert.IsTrue(queue.TryEnqueue(new() { Kind = OutboundItem.Operation.RawChannelWrite, ChannelId = 1004, Payload = [1] }));
        Assert.AreEqual((5120, 1440, 175u), queue.ResetForReconnect());
        Assert.IsFalse(queue.TryDequeue(out _));
        Assert.IsTrue(queue.TryEnqueue(new() { Kind = OutboundItem.Operation.RawChannelWrite, ChannelId = 1009, Payload = [2] }));
        Assert.IsTrue(queue.TryDequeue(out var fresh));
        Assert.AreEqual((ushort)1009, fresh.ChannelId);

        var disp = new DispChannel(() => { }, graphicsMode: () => (RdpgfxCapVersions.V101, false, true));
        disp.PrepareReconnect(2560, 720, 175);
        disp.RequestResize(3840, 2160, 150, 0);
        byte[]? layout = null;
        disp.AcceptChannel(2, p => layout = p.ToArray());
        disp.OnOpen();
        disp.OnDataReceived([5,0,0,0, 20,0,0,0, 1,0,0,0, 0,10,0,0, 160,5,0,0]);
        Assert.IsNotNull(layout);
        Assert.AreEqual((2560, 1440), disp.GetDesktopState().LastSent);
        Assert.AreEqual(150u, BitConverter.ToUInt32(layout, 48));
    }

    [TestMethod]
    public Task GraphicsFailureReplaysLatestTargetOnceAndKeepsSessionIdentity() =>
        VerifyGraphicsFailureReplaysLatestTargetOnceAndKeepsSessionIdentity(gpu: false);

    [TestMethod, TestCategory("HardwareGpu")]
    public Task GraphicsFailureReplaysLatestTargetOnceAndKeepsSessionIdentityOnGpu() =>
        VerifyGraphicsFailureReplaysLatestTargetOnceAndKeepsSessionIdentity(gpu: true);

    private static async Task VerifyGraphicsFailureReplaysLatestTargetOnceAndKeepsSessionIdentity(bool gpu)
    {
        var tap = new DisplayTap();
        using var first = new AsyncPipeStream();
        using var second = new AsyncPipeStream();
        await using var session = new HvRdpSession(new()
        {
            VmId = Guid.NewGuid(), EnhancedMode = true, Width = 1280, Height = 800,
            PacketTap = tap, ForceSoftwareRendering = !gpu
        });
        var endpoints = (session.Clipboard, session.AudioOutput, session.AudioInput);
        int connected = 0, attempts = 0, disconnected = 0;
        var done = new TaskCompletionSource<HvRdpDisconnectInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        var frames = Channel.CreateUnbounded<(int Width, int Height, long Sequence)>();
        session.Connected += _ => Interlocked.Increment(ref connected);
        session.Disconnected += d => { Interlocked.Increment(ref disconnected); done.TrySetResult(d); };
        if (!gpu)
            session.FrameReceived += f => frames.Writer.TryWrite((f.Width, f.Height, f.Sequence));
        IHvRdpGpuFrameReader? reader = null;
        using var subscription = gpu ? session.SubscribeGpuFrames(() =>
        {
            using var frame = reader!.TakeLatest();
            if (frame is not null)
                frames.Writer.TryWrite((frame.Width, frame.Height, frame.Sequence));
        }, out reader) : null;

        async Task<T> Next<T>(Channel<T> channel)
        {
            var next = channel.Reader.ReadAsync().AsTask();
            if (await Task.WhenAny(next, done.Task).WaitAsync(Deadline) == done.Task)
                Assert.Fail($"Unexpected disconnect: {await done.Task}");
            return await next;
        }

        session.Runtime.StartCore(() => (++attempts switch
        {
            1 => first, 2 => second, _ => throw new InvalidOperationException("Third connection")
        }, Stream.Null));
        Handshake(first, 1004, 1280, 800);
        OpenGraphics(first, 1004);
        SendSolidFrame(first, 1004, 1280, 800, 13);
        Assert.AreEqual((1280, 800, 100u), await Next(tap.Handshakes));
        var initial = await Next(frames);
        Assert.AreEqual((1280, 800), (initial.Width, initial.Height));
        Assert.AreEqual(RdpgfxCapVersions.V100, session.NegotiatedGfxVersion);
        Assert.IsTrue(session.Input.RequestResize(3840, 2160, 150));
        Assert.AreEqual((3840, 2160, 150u), await Next(tap.Layouts));
        SendSolidFrame(first, 1004, 3840, 2160, 13);
        var before = await Next(frames);
        Assert.AreEqual((3840, 2160), (before.Width, before.Height));
        // Leave a partial DVC message on the old binding.
        first.Enqueue(WrapStaticChannelSingleChunkTpkt(User, 1004, [0x20,1,50,0xe0]));
        first.Enqueue(ErrorInfo());
        first.Enqueue(BuildMcsDisconnectProviderUltimatumTpkt(1));

        Handshake(second, 1009, 2560, 1440);
        Assert.AreEqual((2560, 1440, 150u), await Next(tap.Handshakes));
        Assert.AreEqual(0u, session.NegotiatedGfxVersion);
        Assert.IsNull(session.CaptureFrame());
        Assert.AreEqual(0, disconnected);
        OpenGraphics(second, 1009);
        Assert.AreEqual((2560, 1440, 150u), await Next(tap.Layouts));
        SendSolidFrame(second, 1009, 2560, 1440, 77);
        var after = await Next(frames);
        Assert.AreEqual((2560, 1440), (after.Width, after.Height));
        Assert.IsTrue(after.Sequence > before.Sequence);
        using var capture = session.CaptureFrame();
        Assert.IsNotNull(capture);
        Assert.AreEqual((byte)77, capture.Pixels[0]);
        Assert.AreSame(endpoints.Clipboard, session.Clipboard);
        Assert.AreSame(endpoints.AudioOutput, session.AudioOutput);
        Assert.AreSame(endpoints.AudioInput, session.AudioInput);
        Assert.IsTrue(session.Input.RequestResize(5120, 1440, 125));
        Assert.AreEqual((2560, 720, 125u), await Next(tap.Layouts));
        Assert.AreEqual(1, connected);
        Assert.AreEqual(0, disconnected);
        second.Enqueue(ErrorInfo());
        second.Enqueue(BuildMcsDisconnectProviderUltimatumTpkt(1));
        var result = await done.Task.WaitAsync(Deadline);
        Assert.AreEqual(0x112fu, result.NativeSubCode);
        Assert.AreEqual(HvRdpErrorCode.None, result.ErrorCode);
        Assert.AreEqual(2, attempts);
        Assert.AreEqual(1, disconnected);
    }

    [TestMethod]
    [DataRow(2560, 1440, true, 0x112f)]
    [DataRow(3840, 2160, true, 0x112e)]
    [DataRow(3840, 2160, false, 0x112f)]
    [DataRow(3840, 2160, true, 0x1112f)]
    public async Task NoRetryForSmallDesktopOtherErrorsOrIncompleteHandshake(int width, int height, bool activate, int error)
    {
        using var pipe = new AsyncPipeStream();
        await using var session = new HvRdpSession(new()
        {
            VmId = Guid.NewGuid(), EnhancedMode = true, Width = width, Height = height, ForceSoftwareRendering = true
        });
        int attempts = 0, connected = 0;
        var done = new TaskCompletionSource<HvRdpDisconnectInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        session.Connected += _ => connected++;
        session.Disconnected += d => done.TrySetResult(d);
        session.Runtime.StartCore(() => { attempts++; return (pipe, Stream.Null); });
        Handshake(pipe, 1004, (ushort)width, (ushort)height, activate);
        pipe.Enqueue(ErrorInfo((uint)error));
        pipe.Enqueue(BuildMcsDisconnectProviderUltimatumTpkt(1));
        pipe.Complete();
        Assert.AreEqual((uint)error, (await done.Task.WaitAsync(Deadline)).NativeSubCode);
        Assert.AreEqual(1, attempts);
        Assert.AreEqual(activate ? 1 : 0, connected);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task InitialDesktopRetryClearsErrorAndHonorsDispose(bool cancel)
    {
        using var first = new AsyncPipeStream();
        using var second = new AsyncPipeStream();
        var tap = new DisplayTap();
        await using var session = new HvRdpSession(new()
        {
            VmId = Guid.NewGuid(), EnhancedMode = true, Width = 3840, Height = 2160,
            DesktopScale = 175, PacketTap = tap, ForceSoftwareRendering = true
        });
        int attempts = 0;
        var done = new TaskCompletionSource<HvRdpDisconnectInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        session.Disconnected += d => done.TrySetResult(d);
        session.Runtime.StartCore(() => (++attempts == 1 ? first : second, Stream.Null));
        Handshake(first, 1004, 3840, 2160);
        first.Enqueue(ErrorInfo());
        await tap.ErrorSeen.Task.WaitAsync(Deadline);
        if (cancel)
        {
            await session.DisposeAsync();
            Assert.AreEqual(1, attempts);
            Assert.IsTrue((await done.Task.WaitAsync(Deadline)).CancelledByCaller);
        }
        else
        {
            first.Complete();
            Handshake(second, 1009, 2560, 1440);
            second.Complete();
            var result = await done.Task.WaitAsync(Deadline);
            Assert.AreEqual(0u, result.NativeSubCode);
            Assert.AreEqual(HvRdpErrorCode.None, result.ErrorCode);
            Assert.AreEqual(2, attempts);
            Assert.IsTrue(tap.Handshakes.Reader.TryRead(out var initial));
            Assert.IsTrue(tap.Handshakes.Reader.TryRead(out var retry));
            Assert.AreEqual((3840, 2160, 175u), initial);
            Assert.AreEqual((2560, 1440, 175u), retry);
        }
    }
}

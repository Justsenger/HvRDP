using System.Threading.Channels;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace HvRDP.UnitTests;

public sealed partial class ReviewFixesAndAutoDetectTests
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task V100ResizeSequencePublishesFreshFramesAcrossRepeated4KRequests(bool failFirst4K)
    {
        using var first = new AsyncPipeStream();
        using var second = new AsyncPipeStream();
        var tap = new DisplayTap();
        await using var session = new HvRdpSession(new()
        {
            VmId = Guid.NewGuid(), EnhancedMode = true, ForceSoftwareRendering = true,
            Width = 1280, Height = 800, PacketTap = tap
        });
        int attempts = 0, connected = 0;
        long previous = -1;
        byte marker = 0;
        var frames = Channel.CreateUnbounded<(int Width, int Height, long Sequence)>();
        var done = new TaskCompletionSource<HvRdpDisconnectInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        session.Connected += _ => Interlocked.Increment(ref connected);
        session.Disconnected += info => done.TrySetResult(info);
        session.FrameReceived += f => frames.Writer.TryWrite((f.Width, f.Height, f.Sequence));
        session.StartCore(() => (++attempts switch
        {
            1 => first, 2 => second, _ => throw new InvalidOperationException("Unexpected connection")
        }, Stream.Null));

        AsyncPipeStream stream = first;
        ushort channel = 1004;
        async Task CheckFrame(ushort width, ushort height)
        {
            SendSolidFrame(stream, channel, width, height, ++marker);
            var frame = await frames.Reader.ReadAsync().AsTask().WaitAsync(Deadline);
            Assert.AreEqual(((int)width, (int)height), (frame.Width, frame.Height));
            Assert.IsTrue(frame.Sequence > previous);
            previous = frame.Sequence;
            using var capture = session.CaptureFrame();
            Assert.IsNotNull(capture);
            Assert.AreEqual(marker, capture.Pixels[0]);
            Assert.IsFalse(done.Task.IsCompleted);
        }

        async Task Resize(int width, int height, ushort expectedWidth, ushort expectedHeight)
        {
            Assert.IsTrue(session.Input.RequestResize(width, height, 100));
            var sent = await tap.Layouts.Reader.ReadAsync().AsTask().WaitAsync(Deadline);
            Assert.AreEqual(((int)expectedWidth, (int)expectedHeight, 100u), sent);
            await CheckFrame(expectedWidth, expectedHeight);
        }

        Handshake(first, channel, 1280, 800);
        OpenGraphics(first, channel);
        await CheckFrame(1280, 800);
        Assert.AreEqual((1280, 800, 100u), await tap.Handshakes.Reader.ReadAsync().AsTask().WaitAsync(Deadline));
        await Resize(5120, 1440, 4096, 1152);
        await Resize(3840, 2160, 3840, 2160);
        if (failFirst4K)
        {
            first.Enqueue(ErrorInfo());
            first.Complete();
            stream = second;
            channel = 1010;
            Handshake(second, channel, 2560, 1440);
            OpenGraphics(second, channel);
            Assert.AreEqual((2560, 1440, 100u), await tap.Handshakes.Reader.ReadAsync().AsTask().WaitAsync(Deadline));
            Assert.AreEqual((2560, 1440, 100u), await tap.Layouts.Reader.ReadAsync().AsTask().WaitAsync(Deadline));
            await CheckFrame(2560, 1440);
        }

        await Resize(2560, 1440, 2560, 1440);
        await Resize(3840, 2160, failFirst4K ? (ushort)2560 : (ushort)3840, failFirst4K ? (ushort)1440 : (ushort)2160);
        await Resize(1920, 1080, 1920, 1080);
        await Resize(1280, 800, 1280, 800);
        stream.Complete();
        var final = await done.Task.WaitAsync(Deadline);
        Assert.AreEqual(HvRdpErrorCode.None, final.ErrorCode);
        Assert.AreEqual(0u, final.NativeSubCode);
        Assert.AreEqual(failFirst4K ? 2 : 1, attempts);
        Assert.AreEqual(1, connected);
    }

    // The frame and the most recent request can be on opposite sides of the
    // budget. Preserve the requested scale and the last caller-owned frame.
    [TestMethod]
    [DataRow(3840, 2160, 1920, 1080, true)]
    [DataRow(1280, 800, 5120, 1440, true)]
    [DataRow(1920, 1080, 2560, 1440, false)]
    public async Task ActiveAndRequestedDimensionsAreIndependentFallbackInputs(
        int frameWidth, int frameHeight, int requestedWidth, int requestedHeight, bool retry)
    {
        using var first = new AsyncPipeStream();
        using var second = new AsyncPipeStream();
        var tap = new DisplayTap();
        await using var session = new HvRdpSession(new()
        {
            VmId = Guid.NewGuid(), EnhancedMode = true, ForceSoftwareRendering = true, PacketTap = tap,
            Width = 1280, Height = 800
        });
        var drawn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var done = new TaskCompletionSource<HvRdpDisconnectInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        int attempts = 0;
        session.FrameReceived += _ => drawn.TrySetResult();
        session.Disconnected += info => done.TrySetResult(info);
        session.StartCore(() => (++attempts == 1 ? first : second, Stream.Null));
        Handshake(first, 1004, 1280, 800);
        OpenGraphics(first, 1004);
        SendSolidFrame(first, 1004, (ushort)frameWidth, (ushort)frameHeight, 123);
        await drawn.Task.WaitAsync(Deadline);
        using var previous = session.CaptureFrame();
        Assert.IsNotNull(previous);
        Assert.IsTrue(session.Input.RequestResize(requestedWidth, requestedHeight, 175));
        var sent = await tap.Layouts.Reader.ReadAsync().AsTask().WaitAsync(Deadline);
        Assert.AreEqual(requestedWidth == 5120 ? (4096, 1152, 175u) : (requestedWidth, requestedHeight, 175u), sent);
        first.Enqueue(ErrorInfo());
        first.Complete();
        Handshake(second, 1010, 2560, 1440);
        second.Complete();
        var exit = await done.Task.WaitAsync(Deadline);
        Assert.AreEqual(retry ? 2 : 1, attempts);
        Assert.AreEqual(retry ? 0u : 0x112fu, exit.NativeSubCode);
        Assert.AreEqual((byte)123, previous.Pixels[0]);
        Assert.AreEqual((1280, 800, 100u), await tap.Handshakes.Reader.ReadAsync().AsTask().WaitAsync(Deadline));
        if (retry)
            Assert.AreEqual(requestedWidth == 5120 ? (2560, 720, 175u) : (1920, 1080, 175u),
                await tap.Handshakes.Reader.ReadAsync().AsTask().WaitAsync(Deadline));
    }
}

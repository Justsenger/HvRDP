using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace HvRDP.UnitTests;

public sealed partial class ReviewFixesAndAutoDetectTests
{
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

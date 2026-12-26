using HvRDP.Channels;
using HvRDP.Graphics;

namespace HvRDP.Tests;

public sealed partial class AutoDetectAndEdgeCaseTests
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task LoginAndPublishedDesktopReplayLatestResizeThroughSession(bool lateChannel)
    {
        using var pipe = new AsyncPipeStream();
        var tap = new DisplayTap();
        await using var session = new HvRdpSession(new()
        {
            VmId = Guid.NewGuid(), EnhancedMode = true, Width = 320, Height = 240,
            ForceSoftwareRendering = true, PacketTap = tap
        });
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var login = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var rejected = new TaskCompletionSource<uint>(TaskCreationOptions.RunContinuationsAsynchronously);
        session.FrameReceived += _ => first.TrySetResult();
        session.LoginCompleted += () => login.TrySetResult();
        session.ResizeRejected += error => rejected.TrySetResult(error);

        session.Runtime.StartCore(() => (pipe, Stream.Null));
        Handshake(pipe, 1004, 320, 240);
        pipe.Enqueue(BuildDrdynvcCreateRequestTpkt(User, 1004, 1, RdpgfxChannel.DvcChannelName));
        pipe.Enqueue(BuildDrdynvcZgfxUncompressedTpkt(User, 1004, 1,
            BuildRdpgfxCapsConfirmPdu(RdpgfxCapVersions.V100, RdpgfxCapsFlags.AvcDisabled)));
        void OpenDisplay()
        {
            pipe.Enqueue(BuildDrdynvcCreateRequestTpkt(User, 1004, 2, DispChannel.DvcChannelName));
            pipe.Enqueue(WrapStaticChannelSingleChunkTpkt(User, 1004, [0x30,2, 5,0,0,0, 20,0,0,0, 1,0,0,0, 0,32,0,0, 0,32,0,0]));
        }
        if (!lateChannel) OpenDisplay();
        SendSolidFrame(pipe, 1004, 320, 240, 7);
        await first.Task.WaitAsync(Deadline);
        Assert.IsTrue(session.Input.RequestResize(1280, 720, 100));
        if (!lateChannel)
        {
            Assert.AreEqual((1280, 720, 100u), await tap.Layouts.Reader.ReadAsync().AsTask().WaitAsync(Deadline));
            // Inject the internal rejection, without inventing a new wire PDU.
            session.Runtime.OnResizeRejectedInternal(0x15);
        }
        Assert.AreEqual(0x15u, await rejected.Task.WaitAsync(Deadline));
        Assert.IsTrue(session.Input.RequestResize(1601, 900, 175));
        pipe.Enqueue(BuildMcsSendDataIndicationTpkt(User, Io, BuildServerShareDataPdu(Share, 0x26, [0,0,0,0])));
        await login.Task.WaitAsync(Deadline);
        Assert.IsFalse(tap.Layouts.Reader.TryPeek(out _));
        SendSolidFrame(pipe, 1004, 320, 240, 8);
        if (lateChannel) OpenDisplay();
        Assert.AreEqual((1600, 900, 175u), await tap.Layouts.Reader.ReadAsync().AsTask().WaitAsync(Deadline));
        Assert.IsTrue(session.Input.RequestResize(1600, 900, 175));
        Assert.IsTrue(session.Input.RequestResize(1600, 900, 200));
        Assert.AreEqual((1600, 900, 200u), await tap.Layouts.Reader.ReadAsync().AsTask().WaitAsync(Deadline));
        Assert.IsFalse(tap.Layouts.Reader.TryPeek(out _));

        // Simulate Windows 11 22631+ post-logon user desktop reset back to 320x240 after layout was sent:
        // RdpgfxChannel ResetGraphics(320, 240) + concurrent caller retry must coalesce and replay (1600, 900, 200) once.
        SendSolidFrame(pipe, 1004, 320, 240, 9);
        Assert.IsTrue(session.Input.RequestResize(1600, 900, 200));
        Assert.AreEqual((1600, 900, 200u), await tap.Layouts.Reader.ReadAsync().AsTask().WaitAsync(Deadline));
        Assert.IsFalse(tap.Layouts.Reader.TryPeek(out _));
    }
}

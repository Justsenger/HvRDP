using System.Reflection;
using HvRDP.Channels;
using HvRDP.Graphics;

namespace HvRDP.Tests.AudioAndLifecycle;

[TestClass]
[DoNotParallelize]
public sealed class CallbackTests
{
    public enum Notification
    {
        Connected, LoginCompleted, FrameReceived, CursorChanged, ResizeRejected,
        DesktopScaleModeChanged, GfxCapsConfirmed, Disconnected, ClipboardReady,
        RemoteClipboardReset, ClipboardReceived, FilesReceived, PlaybackReady, AudioReceived, CaptureReady
    }

    private static void Subscribe(HvRdpSession session, Notification eventId, Action<object?> observer)
    {
        switch (eventId)
        {
            case Notification.Connected: session.Connected += x => observer(x); break;
            case Notification.LoginCompleted: session.LoginCompleted += () => observer(null); break;
            case Notification.FrameReceived: session.FrameReceived += x => observer(x); break;
            case Notification.CursorChanged: session.CursorChanged += x => observer(x); break;
            case Notification.ResizeRejected: session.ResizeRejected += x => observer(x); break;
            case Notification.DesktopScaleModeChanged: session.DesktopScaleModeChanged += () => observer(null); break;
            case Notification.GfxCapsConfirmed: session.GfxCapsConfirmed += x => observer(x); break;
            case Notification.Disconnected: session.Disconnected += x => observer(x); break;
            case Notification.ClipboardReady: session.Clipboard!.AvailabilityChanged += x => observer(x); break;
            case Notification.RemoteClipboardReset: session.Clipboard!.RemoteClipboardReset += x => observer(x); break;
            case Notification.ClipboardReceived: session.Clipboard!.ClipboardReceived += x => observer(x); break;
            case Notification.FilesReceived: session.Clipboard!.FilesReceived += x => observer(x); break;
            case Notification.PlaybackReady: session.AudioOutput!.AvailabilityChanged += x => observer(x); break;
            case Notification.AudioReceived: session.AudioOutput!.AudioReceived += x => observer(x); break;
            case Notification.CaptureReady: session.AudioInput!.AvailabilityChanged += x => observer(x); break;
            default: throw new ArgumentOutOfRangeException(nameof(eventId));
        }
    }

    private static void Trigger(OfflineSession run, Notification id)
    {
        var peer = run.Peer;
        switch (id)
        {
            case Notification.Connected: break;
            case Notification.Disconnected: peer.End(); break;
            case Notification.LoginCompleted: peer.Login(); break;
            case Notification.CursorChanged: run.Session.Runtime.CreateUpdates().OnPointerHidden(); break;
            case Notification.ResizeRejected: run.Session.Runtime.OnResizeRejectedInternal(0x15); break;
            case Notification.FrameReceived: peer.OpenGraphics(); peer.Frame(29); break;
            case Notification.DesktopScaleModeChanged: peer.OpenGraphics(localScale: true); break;
            case Notification.GfxCapsConfirmed: peer.OpenGraphics(); break;
            case Notification.PlaybackReady: peer.OpenOutput(); break;
            case Notification.AudioReceived: peer.OpenOutput(); peer.Audio(42); break;
            case Notification.CaptureReady: peer.OpenInput(); break;
            case Notification.ClipboardReady: peer.OpenClipboard(); break;
            case Notification.ClipboardReceived:
            case Notification.RemoteClipboardReset: peer.OpenClipboard(); peer.Text("clip"); break;
            case Notification.FilesReceived: peer.OpenClipboard(); peer.Files(); break;
            default: throw new ArgumentOutOfRangeException(nameof(id));
        }
    }

    private static void CheckArgument(Notification id, object? value, HvRdpSession session)
    {
        switch (id)
        {
            case Notification.Connected: Assert.IsTrue(((HvRdpConnectedInfo)value!).EnhancedMode); break;
            case Notification.Disconnected:
                Assert.AreEqual(HvRdpErrorCode.None, ((HvRdpDisconnectInfo)value!).ErrorCode);
                break;
            case Notification.FrameReceived: Assert.AreEqual((byte)29, ((HvRdpFrame)value!).Pixels[0]); break;
            case Notification.CursorChanged: Assert.IsTrue(((HvRdpCursorUpdate)value!).IsHidden); break;
            case Notification.ResizeRejected: Assert.AreEqual(0x15u, (uint)value!); break;
            case Notification.DesktopScaleModeChanged: Assert.IsTrue(session.RequiresLocalDesktopScale); break;
            case Notification.GfxCapsConfirmed: Assert.AreEqual(RdpgfxCapVersions.V100, (uint)value!); break;
            case Notification.RemoteClipboardReset: Assert.AreNotEqual(0u, (uint)value!); break;
            case Notification.ClipboardReceived: Assert.AreEqual("clip", ((HvRdpClipboardSnapshot)value!).Text); break;
            case Notification.FilesReceived:
                Assert.AreEqual("test.pcm", ((HvRdpRemoteFileList)value!).Entries.Single().RelativePath);
                break;
            case Notification.AudioReceived: Assert.AreEqual((byte)42, ((HvRdpAudioPacket)value!).PcmBytes[0]); break;
            case Notification.PlaybackReady:
            case Notification.ClipboardReady:
            case Notification.CaptureReady: Assert.IsTrue((bool)value!); break;
            case Notification.LoginCompleted: Assert.IsNull(value); break;
        }
    }

    // A recursive Monitor.Enter on the callback thread could conceal a lock held across a notification.
    private static void AssertOutsideLocks(HvRdpSession session)
    {
        static object Field(object owner, string name) =>
            owner.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(owner)!;
        static void Check(object owner, params string[] names)
        {
            foreach (string name in names)
                Assert.IsFalse(Monitor.IsEntered(Field(owner, name)), $"{owner.GetType().Name}.{name}");
        }
        var runtime = session.Runtime;
        Check(runtime, "_qualityGate", "_lifetimeGate");
        Check(runtime.Graphics, "_gate");
        Check(Field(runtime, "_compositor"), "_cursorGate", "_captureGate", "_frontGate");
        Check(Field(runtime, "_dispChannel"), "_gate");
        Check(runtime.Run.Outbound, "_gate");
        Check(session.AudioInput!, "_gate", "_wireGate");
        Check(session.AudioOutput!, "_gate");
        Check(session.Clipboard!, "_gate");
        Assert.IsFalse(Monitor.IsEntered(((DesktopState)Field(runtime, "_desktop")).Gate));
        Assert.IsFalse(Monitor.IsEntered(runtime.Run.CapsEvents));
    }

    [TestMethod]
    [DataRow(Notification.Connected, false)]
    [DataRow(Notification.Connected, true)]
    [DataRow(Notification.LoginCompleted, false)]
    [DataRow(Notification.LoginCompleted, true)]
    [DataRow(Notification.FrameReceived, false)]
    [DataRow(Notification.FrameReceived, true)]
    [DataRow(Notification.CursorChanged, false)]
    [DataRow(Notification.CursorChanged, true)]
    [DataRow(Notification.ResizeRejected, false)]
    [DataRow(Notification.ResizeRejected, true)]
    [DataRow(Notification.DesktopScaleModeChanged, false)]
    [DataRow(Notification.DesktopScaleModeChanged, true)]
    [DataRow(Notification.GfxCapsConfirmed, false)]
    [DataRow(Notification.GfxCapsConfirmed, true)]
    [DataRow(Notification.Disconnected, false)]
    [DataRow(Notification.Disconnected, true)]
    [DataRow(Notification.ClipboardReady, false)]
    [DataRow(Notification.ClipboardReady, true)]
    [DataRow(Notification.RemoteClipboardReset, false)]
    [DataRow(Notification.RemoteClipboardReset, true)]
    [DataRow(Notification.ClipboardReceived, false)]
    [DataRow(Notification.ClipboardReceived, true)]
    [DataRow(Notification.FilesReceived, false)]
    [DataRow(Notification.FilesReceived, true)]
    [DataRow(Notification.PlaybackReady, false)]
    [DataRow(Notification.PlaybackReady, true)]
    [DataRow(Notification.AudioReceived, false)]
    [DataRow(Notification.AudioReceived, true)]
    [DataRow(Notification.CaptureReady, false)]
    [DataRow(Notification.CaptureReady, true)]
    public async Task ThrowingSubscriberCannotBlockReentryOrShutdown(Notification id, bool disposeInside)
    {
        await using var run = new OfflineSession();
        var session = run.Session;
        var observed = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
        var continued = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int attempts = 0, deliveries = 0;
        Subscribe(session, id, value =>
        {
            Interlocked.Increment(ref attempts);
            if (value is HvRdpFrame borrowed) borrowed.Dispose();
            throw new InvalidOperationException("subscriber failure");
        });
        Subscribe(session, id, value =>
        {
            if (Interlocked.Increment(ref deliveries) != 1) return;
            try
            {
                Assert.AreEqual(1, Volatile.Read(ref attempts));
                AssertOutsideLocks(session);
                CheckArgument(id, value, session);
                using var frame = session.CaptureFrame();
                if (id == Notification.FrameReceived)
                {
                    Assert.IsNotNull(frame);
                    Assert.AreEqual((byte)29, frame.Pixels[0]);
                }
                bool connected = id != Notification.Disconnected;
                Assert.AreEqual(connected, session.SetQualityMode(session.QualityMode));
                Assert.AreEqual(connected, session.Input.RequestResize(640, 480));
                Assert.AreEqual(id == Notification.FrameReceived, session.Input.SendScanCode(30, false, true));
                // The event must return before its own session loop can finish.
                observed.TrySetResult(disposeInside ? session.DisposeAsync().AsTask() : Task.CompletedTask);
            }
            catch (Exception error) { observed.TrySetException(error); }
        });
        session.AudioOutput!.AudioReceived += p =>
        {
            if (p.PcmBytes[0] == 93) continued.TrySetResult();
        };

        run.Start();
        await run.Connected.Task.WaitAsync(TimeSpan.FromSeconds(8));
        Trigger(run, id);
        var cleanup = await observed.Task.WaitAsync(TimeSpan.FromSeconds(8));
        await cleanup.WaitAsync(TimeSpan.FromSeconds(8));
        if (!disposeInside && id != Notification.Disconnected)
        {
            run.Peer.OpenOutput();
            run.Peer.Audio(93);
            await continued.Task.WaitAsync(TimeSpan.FromSeconds(8));
            Assert.IsFalse(run.Done.Task.IsCompleted);
        }
        await run.Stop().WaitAsync(TimeSpan.FromSeconds(8));
        var end = await run.Done.Task.WaitAsync(TimeSpan.FromSeconds(8));
        Assert.AreEqual(id == Notification.Disconnected ? HvRdpErrorCode.None : HvRdpErrorCode.Cancelled,
            end.ErrorCode, end.Message);
        Assert.AreEqual(1, run.Connects);
        Assert.AreEqual(1, run.Disconnects);
        Assert.AreEqual(attempts, deliveries);
    }

    [TestMethod]
    [DataRow(Notification.FrameReceived)]
    [DataRow(Notification.AudioReceived)]
    [DataRow(Notification.ClipboardReceived)]
    [DataRow(Notification.LoginCompleted)]
    public async Task CallbackCanInitiateQualityReconnectAndReceiveNewFrames(Notification id)
    {
        using var next = new OfflinePeer();
        using var wire = new WireSink();
        await using var lab = new OfflineSession();
        var session = lab.Session;
        var accepted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var resumed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Subscribe(session, id, _ =>
        {
            if (!accepted.Task.IsCompleted)
                accepted.TrySetResult(session.SetQualityMode(HvRdpQualityMode.Quality));
        });
        session.FrameReceived += frame =>
        {
            if (frame.Pixels[0] == 81) resumed.TrySetResult();
        };
        lab.Start(n => n == 2 ? (next, wire) : throw new InvalidOperationException("Repeated quality reconnect"));
        await lab.Connected.Task.WaitAsync(TimeSpan.FromSeconds(8));
        Trigger(lab, id);
        Assert.IsTrue(await accepted.Task.WaitAsync(TimeSpan.FromSeconds(8)));
        next.Activate();
        next.OpenGraphics();
        next.Frame(81);
        await resumed.Task.WaitAsync(TimeSpan.FromSeconds(8));
        Assert.AreEqual(HvRdpQualityMode.Quality, session.Runtime.Run.Quality);
        Assert.AreEqual(2, lab.Opens);
        Assert.AreEqual(1, lab.Connects);
        Assert.AreEqual(0, lab.Disconnects);
        await lab.Stop().WaitAsync(TimeSpan.FromSeconds(8));
        Assert.AreEqual(1, lab.Disconnects);
    }

    [TestMethod]
    [DataRow("throw")]
    [DataRow("faulted")]
    [DataRow("dispose")]
    public async Task FileReadCallbackReentersSessionWithoutLeakingFailure(string action)
    {
        await using var run = new OfflineSession();
        var session = run.Session;
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var observed = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
        var audio = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        session.Clipboard!.AvailabilityChanged += available => { if (available) ready.TrySetResult(); };
        session.AudioOutput!.AudioReceived += _ => audio.TrySetResult();
        run.Start();
        run.Peer.OpenClipboard();
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(8));
        Task<bool> announce = session.Clipboard.AnnounceFilesAsync([new("track.pcm", false, 10, null, 0)],
            (index, size, offset, count, _) =>
            {
                try
                {
                    AssertOutsideLocks(session);
                    Assert.AreEqual((0, false, 2L, 4), (index, size, offset, count));
                    using var frame = session.CaptureFrame();
                    Assert.IsTrue(session.SetQualityMode(session.QualityMode));
                    Assert.IsTrue(session.Input.RequestResize(640, 480));
                    Assert.IsFalse(session.Input.SendScanCode(1, false, true));
                    observed.TrySetResult(action == "dispose" ? session.DisposeAsync().AsTask() : Task.CompletedTask);
                }
                catch (Exception error) { observed.TrySetException(error); }
                if (action == "throw") throw new IOException("simulated reader failure");
                return Task.FromException<byte[]?>(new IOException("simulated task failure"));
            });
        ConcurrentRun.Until(() => run.Writes.ClipLists > 0, "No file announcement");
        run.Peer.AcceptFiles();
        Assert.IsTrue(await announce.WaitAsync(TimeSpan.FromSeconds(8)));
        run.Peer.RequestFileBlock();
        var cleanup = await observed.Task.WaitAsync(TimeSpan.FromSeconds(8));
        await cleanup.WaitAsync(TimeSpan.FromSeconds(8));
        if (action != "dispose")
        {
            var reply = await run.Writes.FileReply.Task.WaitAsync(TimeSpan.FromSeconds(8));
            CollectionAssert.AreEqual(CliprdrChannel.BuildPacket(CliprdrChannel.CbFileContentsResponse,
                CliprdrChannel.CbResponseFail, AudioFixture.Dword(77)), reply);
            run.Peer.OpenOutput();
            run.Peer.Audio(42);
            await audio.Task.WaitAsync(TimeSpan.FromSeconds(8));
        }
        await run.Stop().WaitAsync(TimeSpan.FromSeconds(8));
        var end = await run.Done.Task.WaitAsync(TimeSpan.FromSeconds(8));
        Assert.AreEqual(HvRdpErrorCode.Cancelled, end.ErrorCode, end.Message);
    }
}

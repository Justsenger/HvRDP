using System.Collections.Concurrent;
using HvRDP.Channels;
using HvRDP.Graphics;

namespace HvRDP.Tests;

public sealed partial class AutoDetectAndEdgeCaseTests
{
    private sealed class RecordingDiagnosticSink(bool throwOnEveryEvent = false) : IHvRdpDiagnosticSink
    {
        public ConcurrentQueue<HvRdpDiagnosticEvent> Events { get; } = new();

        public void OnDiagnostic(in HvRdpDiagnosticEvent diagnostic)
        {
            Events.Enqueue(diagnostic);
            if (throwOnEveryEvent)
                throw new InvalidOperationException("Simulated diagnostic observer failure.");
        }
    }

    [TestMethod]
    public async Task DiagnosticSinkCapturesNegotiationReconnectCapsAndDisconnectWhileIsolatingFaults()
    {
        using var first = new AsyncPipeStream();
        using var second = new AsyncPipeStream();
        var sink = new RecordingDiagnosticSink(throwOnEveryEvent: true);
        var eventList = new ConcurrentQueue<HvRdpDiagnosticEvent>();

        await using var session = new HvRdpSession(new()
        {
            VmId = Guid.NewGuid(),
            EnhancedMode = true,
            Width = 3840,
            Height = 2160,
            ForceSoftwareRendering = true,
            DiagnosticSink = sink,
        });

        session.DiagnosticReported += d =>
        {
            eventList.Enqueue(d);
            throw new InvalidOperationException("Simulated event subscriber failure.");
        };

        int attempts = 0;
        var reconnect = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondFrame = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var done = new TaskCompletionSource<HvRdpDisconnectInfo>(TaskCreationOptions.RunContinuationsAsynchronously);

        session.FrameReceived += f =>
        {
            if (f.Width == 2560 && f.Height == 1440)
                secondFrame.TrySetResult();
        };
        session.Disconnected += d => done.TrySetResult(d);

        session.Runtime.StartCore(() =>
        {
            if (++attempts == 1)
                return (first, Stream.Null);
            reconnect.TrySetResult();
            return (second, Stream.Null);
        });

        Handshake(first, 1004, 3840, 2160);
        first.Enqueue(ErrorInfo());
        first.Complete();
        await reconnect.Task.WaitAsync(Deadline);

        Handshake(second, 1009, 2560, 1440);
        OpenGraphics(second, 1009);
        SendSolidFrame(second, 1009, 2560, 1440, 77);
        await secondFrame.Task.WaitAsync(Deadline);

        // Emit repeated codec mask observations; only distinct first-seen bits should emit GfxCodecObserved.
        session.Runtime.RecordObservedCodecMaskInternal(RdpgfxObservedCodecBits.ClearCodec);
        session.Runtime.RecordObservedCodecMaskInternal(RdpgfxObservedCodecBits.ClearCodec);
        session.Runtime.RecordObservedCodecMaskInternal(RdpgfxObservedCodecBits.Avc444);
        session.Runtime.RecordObservedCodecMaskInternal(RdpgfxObservedCodecBits.Avc444);

        second.Enqueue(BuildMcsDisconnectProviderUltimatumTpkt(1));
        second.Complete();
        var disconnect = await done.Task.WaitAsync(Deadline);
        Assert.AreEqual(HvRdpErrorCode.None, disconnect.ErrorCode);

        var items = sink.Events.ToArray();
        CollectionAssert.AreEqual(items, eventList.ToArray());

        Assert.AreEqual(2, items.Count(e => e.Kind == HvRdpDiagnosticKind.SecurityNegotiated));
        Assert.AreEqual(2, items.Count(e => e.Kind == HvRdpDiagnosticKind.SessionActivated));

        var reconnecting = items.Single(e => e.Kind == HvRdpDiagnosticKind.SessionReconnecting);
        Assert.AreEqual(HvRdpDiagnosticSeverity.Warning, reconnecting.Severity);
        Assert.AreEqual((long)ReconnectReason.DesktopBudgetFallback, reconnecting.State);
        Assert.AreEqual(0x112F, reconnecting.HResult);

        var gfxInit = items.Single(e => e.Kind == HvRdpDiagnosticKind.GraphicsDeviceInitialized);
        Assert.AreEqual(HvRdpDiagnosticSeverity.Warning, gfxInit.Severity);
        Assert.AreEqual(0L, gfxInit.State);

        var capsConfirmed = items.Single(e => e.Kind == HvRdpDiagnosticKind.GfxCapabilitiesConfirmed);
        Assert.AreEqual((long)RdpgfxCapVersions.V100, capsConfirmed.State);
        Assert.AreEqual((long)RdpgfxCapsFlags.AvcDisabled, capsConfirmed.Value);

        var observedCodecs = items.Where(e => e.Kind == HvRdpDiagnosticKind.GfxCodecObserved).ToArray();
        Assert.AreEqual(2, observedCodecs.Length);
        Assert.AreEqual((long)RdpgfxObservedCodecBits.ClearCodec, observedCodecs[0].State);
        Assert.AreEqual((long)RdpgfxObservedCodecBits.Avc444, observedCodecs[1].State);

        var disconnected = items.Single(e => e.Kind == HvRdpDiagnosticKind.SessionDisconnected);
        Assert.AreEqual(HvRdpDiagnosticSeverity.Information, disconnected.Severity);
        Assert.AreEqual((long)HvRdpErrorCode.None, disconnected.State);
    }

    [TestMethod]
    public void ClipboardTimeoutRecoveryReportsStructuredDiagnostic()
    {
        var sink = new RecordingDiagnosticSink();
        var mux = new StaticChannelMux((_, _) => { });
        var clip = new CliprdrChannel(mux, () => { }, () => true, initialEnableRemoteFileLists: true, diagnostics: sink);
        clip.OnConnected(1005);

        // Deliver CB_CLIP_CAPS (16-byte body) and CB_MONITOR_READY as complete CLIPRDR PDUs.
        byte[] clipCaps =
        [
            0x07, 0x00, 0x00, 0x00, 0x10, 0x00, 0x00, 0x00,
            0x01, 0x00, 0x00, 0x00, 0x01, 0x00, 0x0C, 0x00,
            0x02, 0x00, 0x00, 0x00, 0x3E, 0x00, 0x00, 0x00,
        ];
        byte[] monitorReady = [0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00];
        clip.OnDataReceived(clipCaps);
        clip.OnDataReceived(monitorReady);

        // Announcing text arms the 3-second CB_FORMAT_LIST_RESPONSE timer.
        Assert.IsTrue(clip.SetClipboard(new HvRdpClipboardSnapshot(Text: "hello")));
        _ = clip.CheckTimeoutsAndGetWaitMs((ulong)Environment.TickCount64 + CliprdrChannel.ListAckTimeoutMs + 100UL);

        var evt = sink.Events.Single(e => e.Kind == HvRdpDiagnosticKind.ClipboardTimeoutRecovered);
        Assert.AreEqual(HvRdpDiagnosticSeverity.Warning, evt.Severity);
        Assert.AreEqual(1L, evt.State);
        Assert.AreEqual(1L, evt.Value);
    }
}

using HvRDP.Memory;
using HvRDP.Protocol;

namespace HvRDP.Tests;

[TestClass]
public sealed class ActivationAndDispatchTests
{
    private static HvRdpSession Create() => new(new()
    {
        VmId = Guid.NewGuid(), EnhancedMode = true, ForceSoftwareRendering = true
    });

    private static DemandActiveInfo Demand(int width, int height, ushort flags)
        => new(1, width, height, (flags & 16) != 0, (flags & 128) != 0, (flags & 40) != 0,
            true, true, 20, 20, flags);

    [TestMethod]
    public async Task RecheckFastInputAtActivationAndDequeue()
    {
        await using var session = Create();
        session.Runtime.OnConnectedInternal(new(true, true, true, 0));
        foreach (ushort mask in new ushort[] { 1, 9, 33, 41, 0x1BD, 0x191, 9, 1 })
        {
            session.Runtime.Run.Activate(Demand(1024, 768, mask));
            bool fast = (mask & 40) != 0;
            Assert.AreEqual(fast, session.Input.SynchronizeKeyboard(HvRdpKeyboardToggleState.None));
            Assert.AreEqual(fast, session.Runtime.AllowsFastInput(new() { Kind = OutboundCommandKind.ScanCode }));
            Assert.AreEqual(fast && (mask & 16) != 0, session.Input.SupportsUnicodeInput);
            Assert.AreEqual(fast && (mask & 128) != 0, session.Input.SupportsRelativePointer);
            Assert.AreEqual(fast && (mask & 4) != 0, session.Runtime.AllowsFastInput(new()
                { Kind = OutboundCommandKind.AbsolutePointer, Button = HvRdpPointerButton.XButton2, Down = false }));
        }
    }

    [TestMethod]
    [DataRow(15, 0x7C00)]
    [DataRow(16, 0xF800)]
    public async Task ClassicPaintingUsesActivatedSizeAndPaddedRows(int depth, int red)
    {
        await using var session = Create();
        session.Runtime.OnConnectedInternal(new(true, true, true, 0));
        var bridge = new SessionRuntime.FastPathUpdateBridge(session.Runtime);
        byte[] data = [31, 0, 55, 55, 0, (byte)(red >> 8), 66, 66];
        foreach (int width in new[] { 1280, 640, 1366 })
        {
            session.Runtime.Run.Activate(Demand(width, 480, 9));
            bridge.OnLegacyBitmapUpdate([new(width - 1, 478, width, 480, 1, 2, depth, false, false, data)]);
            using var frame = session.CaptureFrame();
            Assert.IsNotNull(frame);
            Assert.AreEqual(width, frame.Width);
            Assert.AreEqual(480, frame.Height);
            Assert.AreEqual((byte)255, frame.Pixels[479 * width * 4 - 2]);
            Assert.AreEqual((byte)255, frame.Pixels[^4]);
            Assert.AreEqual((byte)0, frame.Pixels[^2]);
        }
        var error = Assert.ThrowsExactly<HvRdpProtocolException>(() =>
            bridge.OnLegacyBitmapUpdate([new(0, 0, 1, 1, 1, 1, 8, true, false, new byte[] { 1 })]));
        Assert.AreEqual(HvRdpErrorCode.CodecError, error.ErrorCode);
    }

    [TestMethod]
    public async Task SurfaceBatchPublishesOnceWithOrWithoutMarkersAndSurvivesSubscriberFailure()
    {
        await using var session = Create();
        session.Runtime.OnConnectedInternal(new(true, true, true, 0));
        var bridge = new SessionRuntime.FastPathUpdateBridge(session.Runtime);
        var arrived = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        session.FrameReceived += _ => throw new InvalidOperationException();
        session.FrameReceived += frame => arrived.TrySetResult(frame.Sequence);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Task dispatcher = session.Runtime.RunDispatcherLoopAsync(stop.Token);
        SurfaceBitsCommand cmd = new(0, 0, 1, 1, 16, 0, 1, 1, new byte[] { 31, 0 });
        bridge.OnSurfaceBits(cmd);
        bridge.OnSurfaceBatchEnd();
        long first = await arrived.Task.WaitAsync(stop.Token);
        arrived = new(TaskCreationOptions.RunContinuationsAsynchronously);
        bridge.OnSurfaceFrameMarker(true, 2);
        bridge.OnSurfaceBits(cmd);
        bridge.OnSurfaceBatchEnd();
        using (var previous = session.CaptureFrame())
        {
            Assert.IsNotNull(previous);
            Assert.AreEqual(first, previous.Sequence);
        }
        bridge.OnSurfaceBits(cmd with { DestLeft = 1, DestRight = 2 });
        bridge.OnSurfaceFrameMarker(false, 2);
        Assert.AreEqual(first + 1, await arrived.Task.WaitAsync(stop.Token));
        stop.Cancel();
        try { await dispatcher; } catch (OperationCanceledException) { }
    }

    [TestMethod]
    public void CaptureDoesNotConsumeNotificationOrLoseOffscreenCursorBaseline()
    {
        using var compositor = new FrameCompositor(false);
        Assert.IsTrue(compositor.SubmitFrame(new byte[64], 4, 4, 16, false));
        long sequence;
        using (var captured = compositor.CaptureLatestFrame())
        using (var published = compositor.ProduceNextFrame())
        {
            Assert.IsNotNull(captured);
            Assert.IsNotNull(published);
            sequence = captured.Sequence;
            Assert.AreEqual(sequence, published.Sequence);
        }
        Assert.IsNull(compositor.ProduceNextFrame());
        compositor.SetCursorShape([0, 0, 255, 255], 1, 1, 0, 0, out _);
        compositor.SetCursorPosition(99, 99);
        Assert.IsNull(compositor.ProduceNextFrame());
        using (var same = compositor.CaptureLatestFrame())
        {
            Assert.IsNotNull(same);
            Assert.AreEqual(sequence, same.Sequence);
        }
        compositor.SetCursorPosition(0, 0);
        using var cursor = compositor.ProduceNextFrame();
        Assert.IsNotNull(cursor);
        Assert.AreEqual((byte)255, cursor.Pixels[2]);
    }

    [TestMethod]
    public async Task ConcurrentDisposalsShareCompletionAndNeverRestart()
    {
        await using var session = Create();
        using var entered = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        session.Runtime.StartCore(() =>
        {
            entered.Set();
            resume.Wait(TimeSpan.FromSeconds(5));
            return (Stream.Null, Stream.Null);
        });
        Assert.IsTrue(entered.Wait(TimeSpan.FromSeconds(3)));
        var first = session.DisposeAsync().AsTask();
        var second = session.DisposeAsync().AsTask();
        Assert.AreSame(first, second);
        Assert.IsFalse(second.IsCompleted);
        Assert.ThrowsExactly<ObjectDisposedException>(() => session.Runtime.StartCore(null));
        resume.Set();
        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(5));
    }

    [TestMethod]
    public async Task BackgroundErrorTakesPrecedenceOverCancellation()
    {
        await using var session = Create();
        var disconnected = new TaskCompletionSource<HvRdpDisconnectInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        session.Disconnected += info => disconnected.TrySetResult(info);
        session.Runtime.StartCore(() =>
        {
            session.Runtime.ReportBackgroundFatalError(new(HvRdpErrorCode.FbrSharedMemoryFailed, "first"));
            session.Runtime.ReportBackgroundFatalError(new(HvRdpErrorCode.InternalError, "second"));
            throw new OperationCanceledException();
        });
        var result = await disconnected.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(HvRdpErrorCode.FbrSharedMemoryFailed, result.ErrorCode);
        Assert.IsFalse(result.CancelledByCaller);
        Assert.AreEqual("first", result.Message);
    }

    [TestMethod]
    public async Task DrainedBatchLeavesNoSignalsAndCloseWakesReader()
    {
        using var q = new OutboundQueue();
        var batch = Enumerable.Repeat(new HvRdpKeyEvent(23, false, true), 128).ToArray();
        for (int i = 0; i < 16; i++)
        {
            Assert.IsTrue(q.TryEnqueueScanCodes(batch));
            Assert.IsTrue(await q.WaitToReadAsync(default));
            for (int j = 0; j < batch.Length; j++) Assert.IsTrue(q.TryDequeue(out _));
            Assert.AreEqual(0, q.PendingWakeups);
        }
        q.ResetForReconnect();
        var wait = q.WaitToReadAsync(default).AsTask();
        Assert.IsFalse(wait.IsCompleted);
        q.Close();
        Assert.IsFalse(await wait.WaitAsync(TimeSpan.FromSeconds(2)));
    }

    [TestMethod]
    public void RecordingChecksUtf8LimitsBeforeWriting()
    {
        var packet = new HvRdpCaptureFormat.PacketRecord(default, default, new string('é', 512), [1]);
        var doc = new HvRdpCaptureFormat.CaptureDocument(new string('é', 32768), 1, 1, false, [packet], []);
        using var valid = new MemoryStream();
        HvRdpCaptureFormat.Write(valid, doc);
        valid.Position = 0;
        var loaded = HvRdpCaptureFormat.Read(valid);
        Assert.AreEqual(doc.Description, loaded.Description);
        Assert.AreEqual(packet.Tag, loaded.Packets.Single().Tag);
        foreach (var bad in new[] { doc with { Description = doc.Description + "1" },
            doc with { Packets = [packet with { Tag = packet.Tag + "1" }] },
            doc with { FrameHashes = [new(1, 1, 1, new byte[31])] },
            doc with { Packets = new HvRdpCaptureFormat.PacketRecord[1_000_001] } })
        {
            using var invalid = new MemoryStream();
            Assert.ThrowsExactly<ArgumentException>(() => HvRdpCaptureFormat.Write(invalid, bad));
            Assert.AreEqual(0L, invalid.Length);
        }
    }
}

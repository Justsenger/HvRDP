using HvRDP.Memory;
using static HvRDP.Tests.AudioAndLifecycle.AudioFixture;

namespace HvRDP.Tests.AudioAndLifecycle;

[TestClass]
[DoNotParallelize]
public sealed class ContractTests
{
    [TestMethod]
    [DataRow(7999, 1, 0, false, 2)]
    [DataRow(8000, 1, 0, true, 2)]
    [DataRow(8000, 2, 1, true, 8)]
    [DataRow(96000, 2, 0, true, 4)]
    [DataRow(96000, 1, 1, true, 4)]
    [DataRow(96001, 2, 1, false, 8)]
    [DataRow(44100, 0, 0, false, 0)]
    [DataRow(48000, 3, 1, false, 12)]
    [DataRow(44100, 1, 255, false, 0)]
    public void AudioFormatValidityAndFrameStride(int rate, int channels, int encoding, bool valid, int stride)
    {
        var format = new HvRdpAudioFormat((uint)rate, (ushort)channels, (HvRdpAudioSampleFormat)encoding);
        Assert.AreEqual(valid, format.IsValid);
        if (valid)
        {
            Assert.AreEqual(stride, format.BlockAlign);
            Assert.AreEqual(stride / channels, format.BytesPerSample);
        }
    }

    [TestMethod]
    [DataRow("Width", 199)]
    [DataRow("Width", 8193)]
    [DataRow("Height", 199)]
    [DataRow("Height", 8193)]
    [DataRow("DesktopScale", 99)]
    [DataRow("DesktopScale", 501)]
    [DataRow("Quality", 3)]
    [DataRow("Quality", 255)]
    [DataRow("ConnectTimeout", -1)]
    [DataRow("ConnectTimeout", 0)]
    [DataRow("ConnectTimeout", 120001)]
    public void InvalidOptionsRejectedBeforeCreatingFramePool(string field, int value)
    {
        var o = OfflineSession.Options;
        var invalid = field switch
        {
            "Width" => o with { Width = value },
            "Height" => o with { Height = value },
            "DesktopScale" => o with { DesktopScale = (uint)value },
            "Quality" => o with { Quality = (HvRdpQualityMode)value },
            "ConnectTimeout" => o with { ConnectTimeout = TimeSpan.FromMilliseconds(value) },
            _ => throw new ArgumentOutOfRangeException(nameof(field))
        };
        var before = Interlocked.Read(ref FrameLeasePool.ActiveLeases);
        var ex = Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new HvRdpSession(invalid));
        Assert.AreEqual(field, ex.ParamName);
        Assert.AreEqual(before, Interlocked.Read(ref FrameLeasePool.ActiveLeases));
    }

    [TestMethod]
    [DataRow(200, 200, 100, true)]
    [DataRow(8192, 200, 500, true)]
    [DataRow(200, 8192, 100, true)]
    [DataRow(4096, 4095, 500, true)]
    [DataRow(4096, 4096, 100, false)]
    [DataRow(8192, 2048, 100, false)]
    [DataRow(8192, 8192, 100, false)]
    [DataRow(199, 480, 100, false)]
    [DataRow(640, 199, 100, false)]
    [DataRow(8193, 480, 100, false)]
    [DataRow(640, 8193, 100, false)]
    [DataRow(640, 480, 99, false)]
    [DataRow(640, 480, 501, false)]
    public async Task OptionsAndRunningResizeShareDimensionAndScaleLimits(int width, int height, int scale, bool valid)
    {
        var options = OfflineSession.Options with { Width = width, Height = height, DesktopScale = (uint)scale };
        if (valid) options.Validate();
        else Assert.ThrowsExactly<ArgumentOutOfRangeException>(options.Validate);
        await using var run = new OfflineSession();
        run.Start();
        await run.Connected.Task.WaitAsync(TimeSpan.FromSeconds(8));
        Assert.AreEqual(valid, run.Session.Input.RequestResize(width, height, (uint)scale));
    }

    [TestMethod]
    [DataRow(false, true, true, true)]
    [DataRow(true, false, true, true)]
    [DataRow(true, true, false, true)]
    [DataRow(true, true, true, false)]
    [DataRow(true, false, false, false)]
    public async Task EndpointCreationDependsOnModeAndIndependentRedirection(bool enhanced, bool clip, bool playback, bool input)
    {
        var options = OfflineSession.Options with
        {
            EnhancedMode = enhanced, RedirectClipboard = clip, RedirectAudioOutput = playback, RedirectAudioInput = input
        };
        var session = new HvRdpSession(options);
        try
        {
            Assert.AreEqual(enhanced && clip, session.Clipboard is not null);
            Assert.AreEqual(enhanced && playback, session.AudioOutput is not null);
            Assert.AreEqual(enhanced && input, session.AudioInput is not null);
            Assert.IsFalse(session.AudioInput?.SendAudio(Mono, [1, 2]) ?? false);
            Assert.IsFalse(session.Input.RequestResize(800, 600));
            Assert.IsFalse(session.SetQualityMode(HvRdpQualityMode.FrameRate));
            Assert.IsFalse(session.Input.SendScanCode(1, false, true));
            Assert.IsNull(session.CaptureFrame());
        }
        finally { await session.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(8)); }
    }

    [TestMethod]
    public async Task InvalidPublicArgumentsDoNotStartOrChangeSession()
    {
        Assert.ThrowsExactly<ArgumentNullException>(() => new HvRdpSession(null!));
        Assert.ThrowsExactly<ArgumentException>(() => new HvRdpSession(OfflineSession.Options with { VmId = Guid.Empty }));
        await using var run = new OfflineSession();
        var session = run.Session;
        Assert.ThrowsExactly<ArgumentNullException>(() => session.SubscribeGpuFrames(null!, out _));
        Assert.ThrowsExactly<ArgumentNullException>(() => session.Clipboard!.SetClipboard(null!));
        Assert.IsNull(session.Runtime.Graphics.Current);
        run.Start();
        await run.Connected.Task.WaitAsync(TimeSpan.FromSeconds(8));
        Assert.IsFalse(session.SetQualityMode((HvRdpQualityMode)255));
        Assert.AreEqual(HvRdpQualityMode.Balanced, session.QualityMode);
        Assert.ThrowsExactly<InvalidOperationException>(() => session.Runtime.StartCore(() => (Stream.Null, Stream.Null)));
        await run.Stop().WaitAsync(TimeSpan.FromSeconds(8));
        Assert.ThrowsExactly<ObjectDisposedException>(() => session.Runtime.StartCore(() => (Stream.Null, Stream.Null)));
        Assert.AreEqual(1, run.Opens);
    }

    [TestMethod]
    [DataRow(0, false)]
    [DataRow(1, true)]
    [DataRow(255, true)]
    [DataRow(256, false)]
    public async Task ScanCodeAdmissionRequiresAPresentedDesktop(int code, bool valid)
    {
        await using var run = new OfflineSession();
        var presented = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        run.Session.FrameReceived += _ => presented.TrySetResult();
        run.Start();
        await run.Connected.Task.WaitAsync(TimeSpan.FromSeconds(8));
        Assert.IsFalse(run.Session.Input.SendScanCode((ushort)code, false, true));
        run.Peer.OpenGraphics();
        run.Peer.Frame(74);
        await presented.Task.WaitAsync(TimeSpan.FromSeconds(8));
        Assert.AreEqual(valid, run.Session.Input.SendScanCode((ushort)code, false, true));
        await run.Stop().WaitAsync(TimeSpan.FromSeconds(8));
        Assert.IsFalse(run.Session.Input.SendScanCode((ushort)code, false, false));
    }

    [TestMethod]
    public async Task RetainedFrameOutlivesConcurrentShutdownAndReturnsFinalSlotExactlyOnce()
    {
        long leases = Interlocked.Read(ref FrameLeasePool.ActiveLeases);
        long bytes = FrameLeasePool.TotalAllocatedUnmanagedBytes;
        await using var lab = new OfflineSession();
        var selected = new TaskCompletionSource<HvRdpFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
        lab.Session.FrameReceived += frame =>
        {
            var copy = frame.Retain();
            if (!selected.TrySetResult(copy)) copy.Dispose();
        };
        lab.Start();
        lab.Peer.OpenGraphics();
        lab.Peer.Frame(68);
        using var held = await selected.Task.WaitAsync(TimeSpan.FromSeconds(8));
        lab.Peer.Frame(69);
        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => lab.Stop())).WaitAsync(TimeSpan.FromSeconds(8));
        Assert.AreEqual(leases + 1, Interlocked.Read(ref FrameLeasePool.ActiveLeases));
        Assert.AreEqual((byte)68, held.Pixels[0]);
        Assert.AreEqual((byte)68, held.Pixels[^4]);
        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Worker(held.Dispose))).WaitAsync(TimeSpan.FromSeconds(8));
        Assert.ThrowsExactly<ObjectDisposedException>(() => held.Retain());
        Assert.ThrowsExactly<ObjectDisposedException>(() => _ = held.PixelPointer);
        Assert.AreEqual(leases, Interlocked.Read(ref FrameLeasePool.ActiveLeases));
        Assert.AreEqual(bytes, FrameLeasePool.TotalAllocatedUnmanagedBytes);
    }
}

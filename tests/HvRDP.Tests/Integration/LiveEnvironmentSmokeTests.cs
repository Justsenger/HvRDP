using HvRDP.Graphics;
using HvRDP.Memory;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static HvRDP.Graphics.D3D11ComInterop;

namespace HvRDP.Tests;

[TestClass, TestCategory("Integration"), DoNotParallelize]
public sealed class LiveEnvironmentSmokeTests
{
    [TestMethod]
    public void SessionStopBeforeConnect_CompletesCleanlyWithoutVm()
    {
        var options = new HvRdpSessionOptions
        {
            VmId = Guid.Parse("12345678-1234-1234-1234-123456789abc"),
            EnhancedMode = false,
            Width = 1024,
            Height = 768,
        };
        var session = new HvRdpSession(options);
        session.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    [TestMethod]
    public async Task LiveVm_BasicSessionFbr_RendersNonBlackFramesInputsAndZeroLeaks()
    {
        string? rawVmId = Environment.GetEnvironmentVariable("HVRDP_LIVE_VM_ID");
        if (string.IsNullOrWhiteSpace(rawVmId) || !Guid.TryParse(rawVmId, out Guid vmId))
            return; // Opt-in live VM test; passes immediately in offline CI.

        long baselineAllocs = FrameLeasePool.ActiveUnmanagedAllocations;
        long baselineBytes = FrameLeasePool.TotalAllocatedUnmanagedBytes;

        var tap = new DiagnosticPacketTap();
        var connectedTcs = new TaskCompletionSource<HvRdpConnectedInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        var nonBlackFrameTcs = new TaskCompletionSource<(int Width, int Height, long NonBlackPixels)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var disconnectedTcs = new TaskCompletionSource<HvRdpDisconnectInfo>(TaskCreationOptions.RunContinuationsAsynchronously);

        var session = new HvRdpSession(new HvRdpSessionOptions
        {
            VmId = vmId,
            EnhancedMode = false,
            Width = 1024,
            Height = 768,
            ConnectTimeout = TimeSpan.FromSeconds(20),
            PacketTap = tap,
        });

        int totalFrames = 0;
        var firstAnyFrameTcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        session.Connected += info => connectedTcs.TrySetResult(info);
        session.Disconnected += info => disconnectedTcs.TrySetResult(info);
        session.FrameReceived += frame =>
        {
            int n = Interlocked.Increment(ref totalFrames);
            firstAnyFrameTcs.TrySetResult(n);
            long nonBlack = CountNonBlackPixels(frame.Pixels);
            if (nonBlack > 256)
                nonBlackFrameTcs.TrySetResult((frame.Width, frame.Height, nonBlack));
        };

        try
        {
            session.Start();

            using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            Task firstConnectOrDisc = await Task.WhenAny(connectedTcs.Task, disconnectedTcs.Task).WaitAsync(timeoutCts.Token);
            if (firstConnectOrDisc == disconnectedTcs.Task)
            {
                HvRdpDisconnectInfo earlyDisc = await disconnectedTcs.Task;
                Assert.Fail($"Disconnected before Connected: {earlyDisc} | Trace={tap.DumpSummary()}");
            }

            HvRdpConnectedInfo connected = await connectedTcs.Task;
            Assert.IsFalse(connected.EnhancedMode);

            // Wait for initial FBR mapping frame (or non-black frame), then nudge pointer/Shift so an idle/sleeping guest display wakes & dirties FBR
            _ = await Task.WhenAny(firstAnyFrameTcs.Task, nonBlackFrameTcs.Task, disconnectedTcs.Task).WaitAsync(timeoutCts.Token);
            if (!nonBlackFrameTcs.Task.IsCompleted && !disconnectedTcs.Task.IsCompleted)
            {
                _ = session.Input.SendPointer(200, 200);
                _ = session.Input.SendScanCode(0x2A, extended: false, down: true);
                _ = session.Input.SendScanCode(0x2A, extended: false, down: false);
            }

            Task frameOrDisc;
            try
            {
                frameOrDisc = await Task.WhenAny(nonBlackFrameTcs.Task, disconnectedTcs.Task).WaitAsync(timeoutCts.Token);
            }
            catch (OperationCanceledException)
            {
                Assert.Fail($"Timed out waiting for non-black FBR frame (totalFrames={totalFrames}). Trace={tap.DumpSummary()}");
                return;
            }

            if (frameOrDisc == disconnectedTcs.Task)
            {
                HvRdpDisconnectInfo midDisc = await disconnectedTcs.Task;
                Assert.Fail($"Session disconnected before non-black frame: {midDisc} | Trace={tap.DumpSummary()}");
            }

            var (frameW, frameH, nonBlackCount) = await nonBlackFrameTcs.Task;
            Assert.IsGreaterThan(0, frameW);
            Assert.IsGreaterThan(0, frameH);
            Assert.IsGreaterThan(64L, nonBlackCount);

            // Verify on-demand CaptureFrame returns a valid leased non-black snapshot
            using (HvRdpFrame? snap = session.CaptureFrame())
            {
                Assert.IsNotNull(snap);
                Assert.AreEqual(frameW, snap.Width);
                Assert.AreEqual(frameH, snap.Height);
                Assert.IsGreaterThan(64L, CountNonBlackPixels(snap.Pixels));
            }

            // Exercise keyboard & pointer FastPath input over live Basic Session
            Assert.IsTrue(session.Input.SendPointer((ushort)(frameW / 2), (ushort)(frameH / 2)));
            Assert.IsTrue(session.Input.SendScanCode(0x2A, extended: false, down: true));  // LShift down
            Assert.IsTrue(session.Input.SendScanCode(0x2A, extended: false, down: false)); // LShift up
            Assert.IsTrue(session.Input.SendPause());
            await Task.Delay(150, timeoutCts.Token);
        }
        finally
        {
            await session.DisposeAsync();
        }

        HvRdpDisconnectInfo disc = await disconnectedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsTrue(disc.CancelledByCaller || disc.ErrorCode == HvRdpErrorCode.None, $"Unexpected disconnect: {disc.ErrorCode} ({disc.Message})");
        Assert.IsGreaterThan(0, totalFrames);

        Assert.AreEqual(baselineAllocs, FrameLeasePool.ActiveUnmanagedAllocations, "Unmanaged frame pool allocation count leaked!");
        Assert.AreEqual(baselineBytes, FrameLeasePool.TotalAllocatedUnmanagedBytes, "Unmanaged frame pool byte count leaked!");
    }

    [TestMethod]
    public async Task LiveVm_EnhancedSessionFrameRate_D3D11ZeroCopyGpuAndCaptureFrame()
    {
        string? rawVmId = Environment.GetEnvironmentVariable("HVRDP_LIVE_VM_ID");
        if (string.IsNullOrWhiteSpace(rawVmId) || !Guid.TryParse(rawVmId, out Guid vmId))
            return;

        long baselineAllocs = FrameLeasePool.ActiveUnmanagedAllocations;
        long baselineBytes = FrameLeasePool.TotalAllocatedUnmanagedBytes;

        for (int attempt = 0; ; attempt++)
        {
            var tap = new DiagnosticPacketTap();
            var connectedTcs = new TaskCompletionSource<HvRdpConnectedInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
            var gpuFrameTcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            var disconnectedTcs = new TaskCompletionSource<HvRdpDisconnectInfo>(TaskCreationOptions.RunContinuationsAsynchronously);

            var session = new HvRdpSession(new HvRdpSessionOptions
            {
                VmId = vmId,
                EnhancedMode = true,
                Width = 1024,
                Height = 768,
                Quality = HvRdpQualityMode.FrameRate,
                ConnectTimeout = TimeSpan.FromSeconds(20),
                PacketTap = tap,
            });

            session.Connected += info => connectedTcs.TrySetResult(info);
            session.Disconnected += info => disconnectedTcs.TrySetResult(info);

            int gpuSignals = 0;
            using IDisposable gpuSub = session.SubscribeGpuFrames(
                () => gpuFrameTcs.TrySetResult(Interlocked.Increment(ref gpuSignals)),
                out IHvRdpGpuFrameReader gpuReader);

            try
            {
                session.Start();

                using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
                Task firstConnectOrDisc = await Task.WhenAny(connectedTcs.Task, disconnectedTcs.Task).WaitAsync(timeoutCts.Token);
                if (firstConnectOrDisc == disconnectedTcs.Task)
                {
                    HvRdpDisconnectInfo earlyDisc = await disconnectedTcs.Task;
                    if (attempt < 2 && IsTransientGuestRdpIddTeardown(earlyDisc))
                    {
                        await session.DisposeAsync();
                        await Task.Delay(600);
                        continue;
                    }
                    Assert.Fail($"Enhanced session disconnected before Connected: {earlyDisc} | Trace={tap.DumpSummary()}");
                }

                HvRdpConnectedInfo connected = await connectedTcs.Task;
                Assert.IsTrue(connected.EnhancedMode);

                Task gpuOrDisc = await Task.WhenAny(gpuFrameTcs.Task, disconnectedTcs.Task).WaitAsync(timeoutCts.Token);
                if (gpuOrDisc == disconnectedTcs.Task)
                {
                    HvRdpDisconnectInfo midDisc = await disconnectedTcs.Task;
                    if (attempt < 2 && IsTransientGuestRdpIddTeardown(midDisc))
                    {
                        await session.DisposeAsync();
                        await Task.Delay(600);
                        continue;
                    }
                    Assert.Fail($"Enhanced session disconnected before first GPU frame: {midDisc} | Trace={tap.DumpSummary()}");
                }

                // Wait up to 5s for a painted desktop GPU frame (beyond pre-LogonUI blinking caret)
                long nonBlackGpuPixels = 0;
                int gpuWidth = 0;
                int gpuHeight = 0;
                var sw = System.Diagnostics.Stopwatch.StartNew();
                while (sw.Elapsed < TimeSpan.FromSeconds(5) && !disconnectedTcs.Task.IsCompleted)
                {
                    using (HvRdpGpuFrame? gf = gpuReader.TakeLatest())
                    {
                        if (gf is not null)
                        {
                            gpuWidth = gf.Width;
                            gpuHeight = gf.Height;
                            nonBlackGpuPixels = ReadSharedGpuFrameNonBlackCount(gf);
                            if (nonBlackGpuPixels > 4096)
                                break;
                        }
                    }

                    _ = session.Input.SendPointer(300, 300);
                    await Task.Delay(80, timeoutCts.Token);
                }

                if (disconnectedTcs.Task.IsCompleted && attempt < 2 && IsTransientGuestRdpIddTeardown(await disconnectedTcs.Task))
                {
                    await session.DisposeAsync();
                    await Task.Delay(600);
                    continue;
                }

                Assert.IsGreaterThan(0u, session.NegotiatedGfxVersion, $"Expected negotiated rdpgfx version > 0. Trace={tap.DumpSummary()}");
                Assert.IsGreaterThan(0u, session.ObservedGfxCodecMask, $"Expected hardware/software rdpgfx codec mask > 0. Trace={tap.DumpSummary()}");
                await WaitForDetectedBandwidthAsync(session, disconnectedTcs.Task, timeoutCts.Token);
                Console.WriteLine($"[LiveAutoDetect] NegotiatedGfx=0x{session.NegotiatedGfxVersion:X8}, Bandwidth={session.DetectedBandwidthKbps} Kbps, AvgRtt={session.DetectedAverageRttMs} ms, BaseRtt={session.DetectedBaseRttMs} ms");
                Assert.IsGreaterThan(10_000u, session.DetectedBandwidthKbps, $"Expected RDP8 NetworkAutoDetect bandwidth > 10 Mbps over VMBus, got {session.DetectedBandwidthKbps} Kbps (avgRtt={session.DetectedAverageRttMs}ms, baseRtt={session.DetectedBaseRttMs}ms). Trace={tap.DumpSummary()}");
                Assert.IsGreaterThan(0, gpuWidth);
                Assert.IsGreaterThan(0, gpuHeight);
                Assert.IsGreaterThan(4096L, nonBlackGpuPixels, $"Expected painted zero-copy GPU texture pixels (ver=0x{session.NegotiatedGfxVersion:X8}, mask=0x{session.ObservedGfxCodecMask:X2}).");

                // Verify on-demand CaptureFrame works seamlessly during active zero-copy GPU delivery
                using (HvRdpFrame? snap = session.CaptureFrame())
                {
                    Assert.IsNotNull(snap);
                    Assert.AreEqual(gpuWidth, snap.Width);
                    Assert.AreEqual(gpuHeight, snap.Height);
                    Assert.IsGreaterThan(4096L, CountNonBlackPixels(snap.Pixels), $"CaptureFrame nonBlack={CountNonBlackPixels(snap.Pixels)} vs gpuNonBlack={nonBlackGpuPixels}, snapSeq={snap.Sequence}, ver=0x{session.NegotiatedGfxVersion:X8}, mask=0x{session.ObservedGfxCodecMask:X2}");
                }
            }
            finally
            {
                await session.DisposeAsync();
            }

            HvRdpDisconnectInfo disc = await disconnectedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.IsTrue(disc.CancelledByCaller || disc.ErrorCode == HvRdpErrorCode.None, $"Unexpected disconnect: {disc}");
            break;
        }

        Assert.AreEqual(baselineAllocs, FrameLeasePool.ActiveUnmanagedAllocations, "Unmanaged frame pool allocation count leaked!");
        Assert.AreEqual(baselineBytes, FrameLeasePool.TotalAllocatedUnmanagedBytes, "Unmanaged frame pool byte count leaked!");
    }

    [TestMethod]
    public async Task LiveVm_EnhancedSessionQualityMode_SoftwareCodecsClearCodecAndProgressiveZeroCopyGpu()
    {
        string? rawVmId = Environment.GetEnvironmentVariable("HVRDP_LIVE_VM_ID");
        if (string.IsNullOrWhiteSpace(rawVmId) || !Guid.TryParse(rawVmId, out Guid vmId))
            return;

        long baselineAllocs = FrameLeasePool.ActiveUnmanagedAllocations;
        long baselineBytes = FrameLeasePool.TotalAllocatedUnmanagedBytes;

        for (int attempt = 0; ; attempt++)
        {
            var tap = new DiagnosticPacketTap();
            var connectedTcs = new TaskCompletionSource<HvRdpConnectedInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
            var gpuFrameTcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            var disconnectedTcs = new TaskCompletionSource<HvRdpDisconnectInfo>(TaskCreationOptions.RunContinuationsAsynchronously);

            // Quality mode sets RDPGFX_CAPS_FLAG_AVC_DISABLED, forcing Windows RDS to transmit
            // lossless/high-sharpness ClearCodec + RFX Progressive over VMBus rdpgfx!
            var session = new HvRdpSession(new HvRdpSessionOptions
            {
                VmId = vmId,
                EnhancedMode = true,
                Width = 1024,
                Height = 768,
                Quality = HvRdpQualityMode.Quality,
                ConnectTimeout = TimeSpan.FromSeconds(20),
                PacketTap = tap,
            });

            session.Connected += info => connectedTcs.TrySetResult(info);
            session.Disconnected += info => disconnectedTcs.TrySetResult(info);

            int gpuSignals = 0;
            using IDisposable gpuSub = session.SubscribeGpuFrames(
                () => gpuFrameTcs.TrySetResult(Interlocked.Increment(ref gpuSignals)),
                out IHvRdpGpuFrameReader gpuReader);

            try
            {
                session.Start();

                using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
                Task firstConnectOrDisc = await Task.WhenAny(connectedTcs.Task, disconnectedTcs.Task).WaitAsync(timeoutCts.Token);
                if (firstConnectOrDisc == disconnectedTcs.Task)
                {
                    HvRdpDisconnectInfo earlyDisc = await disconnectedTcs.Task;
                    if (attempt < 2 && IsTransientGuestRdpIddTeardown(earlyDisc))
                    {
                        await session.DisposeAsync();
                        await Task.Delay(600);
                        continue;
                    }
                    Assert.Fail($"Quality session disconnected before Connected: {earlyDisc} | Trace={tap.DumpSummary()}");
                }

                _ = await connectedTcs.Task;
                Task gpuOrDisc = await Task.WhenAny(gpuFrameTcs.Task, disconnectedTcs.Task).WaitAsync(timeoutCts.Token);
                if (gpuOrDisc == disconnectedTcs.Task)
                {
                    HvRdpDisconnectInfo midDisc = await disconnectedTcs.Task;
                    if (attempt < 2 && IsTransientGuestRdpIddTeardown(midDisc))
                    {
                        await session.DisposeAsync();
                        await Task.Delay(600);
                        continue;
                    }
                    Assert.Fail($"Quality session disconnected before first GPU frame: {midDisc} | Trace={tap.DumpSummary()}");
                }

                long nonBlackGpuPixels = 0;
                int gpuWidth = 0;
                int gpuHeight = 0;
                var sw = System.Diagnostics.Stopwatch.StartNew();
                while (sw.Elapsed < TimeSpan.FromSeconds(5) && !disconnectedTcs.Task.IsCompleted)
                {
                    using (HvRdpGpuFrame? gf = gpuReader.TakeLatest())
                    {
                        if (gf is not null)
                        {
                            gpuWidth = gf.Width;
                            gpuHeight = gf.Height;
                            nonBlackGpuPixels = ReadSharedGpuFrameNonBlackCount(gf);
                            if (nonBlackGpuPixels > 4096)
                                break;
                        }
                    }

                    _ = session.Input.SendPointer(320, 320);
                    await Task.Delay(80, timeoutCts.Token);
                }

                if (disconnectedTcs.Task.IsCompleted && attempt < 2 && IsTransientGuestRdpIddTeardown(await disconnectedTcs.Task))
                {
                    await session.DisposeAsync();
                    await Task.Delay(600);
                    continue;
                }

                uint mask = session.ObservedGfxCodecMask;
                const uint softwareMask =
                    RdpgfxObservedCodecBits.Uncompressed |
                    RdpgfxObservedCodecBits.ClearCodec |
                    RdpgfxObservedCodecBits.Progressive |
                    RdpgfxObservedCodecBits.Planar |
                    RdpgfxObservedCodecBits.CaVideo;
                const uint avcHevcMask =
                    RdpgfxObservedCodecBits.Avc420 |
                    RdpgfxObservedCodecBits.Avc444 |
                    RdpgfxObservedCodecBits.Hevc420;

                Assert.IsGreaterThan(0u, session.NegotiatedGfxVersion);
                await WaitForDetectedBandwidthAsync(session, disconnectedTcs.Task, timeoutCts.Token);
                Assert.IsGreaterThan(10_000u, session.DetectedBandwidthKbps, $"Expected RDP8 NetworkAutoDetect bandwidth > 10 Mbps in Quality mode, got {session.DetectedBandwidthKbps} Kbps.");
                Assert.AreNotEqual(0u, mask & softwareMask, $"Expected software rdpgfx codecs in Quality mode, got mask=0x{mask:X2}.");
                Assert.AreEqual(0u, mask & avcHevcMask, $"Expected zero AVC/HEVC frames when AVC_DISABLED is negotiated in Quality mode, got mask=0x{mask:X2}.");
                Assert.IsGreaterThan(4096L, nonBlackGpuPixels, $"Expected painted GPU pixels from M3 software codecs (ver=0x{session.NegotiatedGfxVersion:X8}, mask=0x{mask:X2}).");

                using (HvRdpFrame? snap = session.CaptureFrame())
                {
                    Assert.IsNotNull(snap);
                    Assert.AreEqual(gpuWidth, snap.Width);
                    Assert.AreEqual(gpuHeight, snap.Height);
                    Assert.IsGreaterThan(4096L, CountNonBlackPixels(snap.Pixels), $"CaptureFrame nonBlack={CountNonBlackPixels(snap.Pixels)} vs gpuNonBlack={nonBlackGpuPixels}, snapSeq={snap.Sequence}, ver=0x{session.NegotiatedGfxVersion:X8}, mask=0x{session.ObservedGfxCodecMask:X2}");
                }
            }
            finally
            {
                await session.DisposeAsync();
            }

            HvRdpDisconnectInfo disc = await disconnectedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.IsTrue(disc.CancelledByCaller || disc.ErrorCode == HvRdpErrorCode.None, $"Unexpected disconnect: {disc}");
            break;
        }

        Assert.AreEqual(baselineAllocs, FrameLeasePool.ActiveUnmanagedAllocations, "Unmanaged frame pool allocation count leaked!");
        Assert.AreEqual(baselineBytes, FrameLeasePool.TotalAllocatedUnmanagedBytes, "Unmanaged frame pool byte count leaked!");
    }

    [TestMethod]
    public async Task LiveVm_EnhancedSessionM4_DynamicResizeOddWidthDpiAndClipboardEndpoint()
    {
        string? rawVmId = Environment.GetEnvironmentVariable("HVRDP_LIVE_VM_ID");
        if (string.IsNullOrWhiteSpace(rawVmId) || !Guid.TryParse(rawVmId, out Guid vmId))
            return;

        long baselineAllocs = FrameLeasePool.ActiveUnmanagedAllocations;
        long baselineBytes = FrameLeasePool.TotalAllocatedUnmanagedBytes;

        for (int attempt = 0; ; attempt++)
        {
            var tap = new DiagnosticPacketTap();
            var connectedTcs = new TaskCompletionSource<HvRdpConnectedInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
            var loginCompletedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var disconnectedTcs = new TaskCompletionSource<HvRdpDisconnectInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
            var resizeRejectedTcs = new TaskCompletionSource<uint>(TaskCreationOptions.RunContinuationsAsynchronously);
            var clipAvailableTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var firstGpuTcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);

            // Connect with odd width 1365x768 @ 150% DPI to verify odd->even 1364x768 alignment & DPI handshake on live guest
            var session = new HvRdpSession(new HvRdpSessionOptions
            {
                VmId = vmId,
                EnhancedMode = true,
                Width = 1365,
                Height = 768,
                DesktopScale = 150,
                Quality = HvRdpQualityMode.Balanced,
                RedirectClipboard = true,
                RedirectFileClipboard = true,
                RedirectAudioOutput = true,
                RedirectAudioInput = true,
                ConnectTimeout = TimeSpan.FromSeconds(20),
                PacketTap = tap,
            });

            Assert.IsNotNull(session.Clipboard);
            Assert.IsNotNull(session.AudioOutput);
            Assert.IsNotNull(session.AudioInput);

            session.Connected += info => connectedTcs.TrySetResult(info);
            session.LoginCompleted += () => loginCompletedTcs.TrySetResult(true);
            session.Disconnected += info => disconnectedTcs.TrySetResult(info);
            session.ResizeRejected += err => resizeRejectedTcs.TrySetResult(err);
            session.Clipboard.AvailabilityChanged += avail =>
            {
                if (avail)
                    clipAvailableTcs.TrySetResult(true);
            };

            int gpuCount = 0;
            using IDisposable gpuSub = session.SubscribeGpuFrames(
                () => firstGpuTcs.TrySetResult(Interlocked.Increment(ref gpuCount)),
                out IHvRdpGpuFrameReader gpuReader);

            try
            {
                session.Start();

                using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
                Task connOrDisc = await Task.WhenAny(connectedTcs.Task, disconnectedTcs.Task).WaitAsync(timeoutCts.Token);
                if (connOrDisc == disconnectedTcs.Task)
                {
                    HvRdpDisconnectInfo earlyDisc = await disconnectedTcs.Task;
                    if (attempt < 2 && IsTransientGuestRdpIddTeardown(earlyDisc))
                    {
                        await session.DisposeAsync();
                        await Task.Delay(600);
                        continue;
                    }
                    Assert.Fail($"M4 session disconnected before Connected: {earlyDisc} | Trace={tap.DumpSummary()}");
                }

                HvRdpConnectedInfo conn = await connectedTcs.Task;
                Assert.IsTrue(conn.EnhancedMode);
                Assert.IsTrue(conn.SupportsUnicodeInput);

                Task gpuOrDisc = await Task.WhenAny(firstGpuTcs.Task, disconnectedTcs.Task).WaitAsync(timeoutCts.Token);
                if (gpuOrDisc == disconnectedTcs.Task)
                {
                    HvRdpDisconnectInfo midDisc = await disconnectedTcs.Task;
                    if (attempt < 2 && IsTransientGuestRdpIddTeardown(midDisc))
                    {
                        await session.DisposeAsync();
                        await Task.Delay(600);
                        continue;
                    }
                    Assert.Fail($"M4 session disconnected before first GPU frame: {midDisc} | Trace={tap.DumpSummary()}");
                }

                // Verify odd width 1365x768 @ 150% settled to exact even 1364x768 painted GPU texture
                int initialW = 0;
                int initialH = 0;
                long nonBlack = 0;
                var sw = System.Diagnostics.Stopwatch.StartNew();
                while (sw.Elapsed < TimeSpan.FromSeconds(5) && !disconnectedTcs.Task.IsCompleted)
                {
                    using (HvRdpGpuFrame? gf = gpuReader.TakeLatest())
                    {
                        if (gf is not null)
                        {
                            initialW = gf.Width;
                            initialH = gf.Height;
                            nonBlack = ReadSharedGpuFrameNonBlackCount(gf);
                            if (nonBlack > 4096)
                                break;
                        }
                    }
                    _ = session.Input.SendPointer(300, 300);
                    await Task.Delay(80, timeoutCts.Token);
                }

                if (disconnectedTcs.Task.IsCompleted && attempt < 2 && IsTransientGuestRdpIddTeardown(await disconnectedTcs.Task))
                {
                    await session.DisposeAsync();
                    await Task.Delay(600);
                    continue;
                }

                Assert.AreEqual(1364, initialW, $"Expected odd width 1365 to settle to 1364x768. Trace={tap.DumpSummary()}");
                Assert.AreEqual(768, initialH);
                Assert.IsGreaterThan(4096L, nonBlack);
                await WaitForDetectedBandwidthAsync(session, disconnectedTcs.Task, timeoutCts.Token);
                Assert.IsGreaterThan(10_000u, session.DetectedBandwidthKbps, $"Expected RDP8 NetworkAutoDetect bandwidth > 10 Mbps in M4 session, got {session.DetectedBandwidthKbps} Kbps.");

                // Issue dynamic resize to 1280x720 @ 125%:
                // - If guest is logged into desktop (disp DVC open), guest resizes dynamically to 1280x720.
                // - If guest is sitting at Windows RDP LogonUI before user sign-in, DispChannel emits ResizeRejected(ERROR_NOT_READY = 0x15) without dropping the connection!
                Assert.IsTrue(session.Input.RequestResize(1280, 720, desktopScale: 125));

                var resizeCheckSw = System.Diagnostics.Stopwatch.StartNew();
                bool dynamicallyResized = false;
                while (resizeCheckSw.Elapsed < TimeSpan.FromSeconds(4) && !resizeRejectedTcs.Task.IsCompleted)
                {
                    using (HvRdpGpuFrame? gf = gpuReader.TakeLatest())
                    {
                        if (gf is { Width: 1280, Height: 720 } && ReadSharedGpuFrameNonBlackCount(gf) > 4096)
                        {
                            dynamicallyResized = true;
                            break;
                        }
                    }
                    await Task.Delay(60, timeoutCts.Token);
                }

                if (!dynamicallyResized)
                {
                    Assert.IsFalse(loginCompletedTcs.Task.IsCompleted, "Logged-in desktop failed to dynamically resize over disp DVC.");
                    uint rejectedCode = await resizeRejectedTcs.Task.WaitAsync(TimeSpan.FromSeconds(2));
                    Assert.AreEqual(0x15u, rejectedCode); // ERROR_NOT_READY while at LogonUI
                }

                if (session.Clipboard.IsAvailable || clipAvailableTcs.Task.IsCompleted)
                {
                    Assert.IsTrue(session.Clipboard.SetClipboard(new HvRdpClipboardSnapshot(Text: "HvRDP-M4-Live-Clipboard")));
                }

                // Exercise Unicode + RelativePointer (capability-gated across Win10/Win11) over live Enhanced Session
                Assert.AreEqual(conn.SupportsRelativePointer, session.Input.SendRelativePointer(8, -4));
                Assert.IsTrue(session.Input.SendUnicodeKey('A', down: true));
                Assert.IsTrue(session.Input.SendUnicodeKey('A', down: false));
                await Task.Delay(150, timeoutCts.Token);
            }
            finally
            {
                await session.DisposeAsync();
            }

            HvRdpDisconnectInfo disc = await disconnectedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.IsTrue(disc.CancelledByCaller || disc.ErrorCode == HvRdpErrorCode.None, $"Unexpected disconnect: {disc}");
            break;
        }

        Assert.AreEqual(baselineAllocs, FrameLeasePool.ActiveUnmanagedAllocations, "Unmanaged frame pool allocation count leaked!");
        Assert.AreEqual(baselineBytes, FrameLeasePool.TotalAllocatedUnmanagedBytes, "Unmanaged frame pool byte count leaked!");
    }

    private static unsafe long ReadSharedGpuFrameNonBlackCount(HvRdpGpuFrame gf)
    {
        Span<uint> levels = [D3D_FEATURE_LEVEL_11_1, D3D_FEATURE_LEVEL_11_0, D3D_FEATURE_LEVEL_10_0];
        int hr = D3D11CreateDevice(null, D3D_DRIVER_TYPE_HARDWARE, D3D11_CREATE_DEVICE_BGRA_SUPPORT, levels, out void* cdev, out _, out void* cctx);
        if (Failed(hr))
            hr = D3D11CreateDevice(null, D3D_DRIVER_TYPE_WARP, D3D11_CREATE_DEVICE_BGRA_SUPPORT, levels, out cdev, out _, out cctx);
        if (Failed(hr) || cdev == null || cctx == null)
            return 0;

        void* dev1 = null;
        void* sharedTex = null;
        void* mutex = null;
        void* stg = null;
        try
        {
            if (Failed(QueryInterface(cdev, IID_ID3D11Device1, out dev1)) || dev1 == null ||
                Failed(Device1_OpenSharedResource1(dev1, gf.TextureHandle.DangerousGetHandle(), IID_ID3D11Texture2D, out sharedTex)) || sharedTex == null ||
                Failed(QueryInterface(sharedTex, IID_IDXGIKeyedMutex, out mutex)) || mutex == null)
            {
                return 0;
            }

            Texture2D_GetDesc(sharedTex, out D3D11_TEXTURE2D_DESC sd);
            if (KeyedMutex_AcquireSync(mutex, gf.ReadKey, 1000) != S_OK)
                return 0;

            try
            {
                D3D11_TEXTURE2D_DESC stgd = sd;
                stgd.Usage = D3D11_USAGE_STAGING;
                stgd.BindFlags = 0;
                stgd.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
                stgd.MiscFlags = 0;
                if (Failed(Device_CreateTexture2D(cdev, in stgd, out stg)) || stg == null ||
                    Failed(Context_Map(cctx, BuildCopiedStaging(cctx, stg, sharedTex), 0, D3D11_MAP_READ, 0, out D3D11_MAPPED_SUBRESOURCE map)))
                {
                    return 0;
                }

                try
                {
                    long nonBlack = 0;
                    byte* basePtr = (byte*)map.pData;
                    for (uint y = 0; y < sd.Height; y++)
                    {
                        byte* row = basePtr + y * map.RowPitch;
                        for (uint x = 0; x < sd.Width; x++)
                        {
                            if ((row[x * 4] | row[x * 4 + 1] | row[x * 4 + 2]) != 0)
                                nonBlack++;
                        }
                    }
                    return nonBlack;
                }
                finally
                {
                    Context_Unmap(cctx, stg, 0);
                }
            }
            finally
            {
                _ = KeyedMutex_ReleaseSync(mutex, gf.ReturnKey);
            }
        }
        finally
        {
            SafeRelease(ref stg);
            SafeRelease(ref mutex);
            SafeRelease(ref sharedTex);
            SafeRelease(ref dev1);
            SafeRelease(ref cctx);
            SafeRelease(ref cdev);
        }

        static void* BuildCopiedStaging(void* ctx, void* dstStg, void* srcShared)
        {
            Context_CopyResource(ctx, dstStg, srcShared);
            return dstStg;
        }
    }

    private static async Task WaitForDetectedBandwidthAsync(HvRdpSession session, Task disconnectedTask, CancellationToken cancellationToken)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (session.DetectedBandwidthKbps == 0 && !disconnectedTask.IsCompleted && sw.Elapsed < TimeSpan.FromSeconds(3))
        {
            await Task.Delay(50, cancellationToken);
        }
    }

    private static bool IsTransientGuestRdpIddTeardown(HvRdpDisconnectInfo disc)
        => !disc.CancelledByCaller && disc.NativeSubCode is 0x11u or 0x12u; // ERRINFO_CLOSE_STACK_ON_DRIVER_FAILURE / ERRINFO_WIN32K_DISCONNECT

    private static long CountNonBlackPixels(ReadOnlySpan<byte> bgra)
    {
        long nonBlack = 0;
        for (int i = 0; i + 3 < bgra.Length; i += 4)
        {
            if ((bgra[i] | bgra[i + 1] | bgra[i + 2]) != 0)
                nonBlack++;
        }
        return nonBlack;
    }

    private sealed class DiagnosticPacketTap : IHvRdpPacketTap
    {
        private readonly List<string> _events = new();

        public void OnPacket(HvRdpPacketDirection direction, HvRdpPacketLayer layer, string channelOrPduTag, ReadOnlySpan<byte> payload)
        {
            lock (_events)
            {
                if (_events.Count < 64)
                {
                    string prefixHex = Convert.ToHexString(payload[..Math.Min(payload.Length, 16)]);
                    _events.Add($"{direction}:{layer}:{channelOrPduTag}[{payload.Length}]={prefixHex}");
                }
            }
        }

        public void OnFrameCommitted(long sequence, int width, int height, ReadOnlySpan<byte> bgraPixels)
        {
            lock (_events)
            {
                if (_events.Count < 64)
                    _events.Add($"FRAME#{sequence}:{width}x{height}(nonBlack={CountNonBlackPixels(bgraPixels)})");
            }
        }

        public string DumpSummary()
        {
            lock (_events)
            {
                return string.Join(" -> ", _events);
            }
        }
    }
}

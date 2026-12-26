using HvRDP.Graphics;
using HvRDP.Memory;

namespace HvRDP.Tests;

public sealed partial class LiveEnvironmentSmokeTests
{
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
}

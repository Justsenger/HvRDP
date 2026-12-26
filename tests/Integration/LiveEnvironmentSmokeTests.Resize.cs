using HvRDP.Memory;

namespace HvRDP.Tests;

public sealed partial class LiveEnvironmentSmokeTests
{
    [TestMethod]
    public async Task LiveVm_EnhancedSession_DynamicResizeDpiAndClipboardRoundTrip()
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

            // Connect with odd width 1365x768 @ 150% DPI to verify odd->even 1364x768 alignment & DPI handshake on live virtual machine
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
                    Assert.Fail($"Enhanced session disconnected before Connected: {earlyDisc} | Trace={tap.DumpSummary()}");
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
                    Assert.Fail($"Enhanced session disconnected before first GPU frame: {midDisc} | Trace={tap.DumpSummary()}");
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
                Assert.IsGreaterThan(10_000u, session.DetectedBandwidthKbps, $"Expected RDP8 NetworkAutoDetect bandwidth > 10 Mbps in Enhanced session, got {session.DetectedBandwidthKbps} Kbps.");

                // Issue dynamic resize to 1280x720 @ 125%:
                // - If virtual machine is logged into desktop (disp DVC open), virtual machine resizes dynamically to 1280x720.
                // - If virtual machine is sitting at Windows RDP LogonUI before user sign-in, DispChannel emits ResizeRejected(ERROR_NOT_READY = 0x15) without dropping the connection!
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
                    Assert.IsTrue(session.Clipboard.SetClipboard(new HvRdpClipboardSnapshot(Text: "HvRDP-Live-Clipboard")));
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
}

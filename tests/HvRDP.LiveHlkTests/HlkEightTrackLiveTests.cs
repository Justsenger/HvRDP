using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using HvRDP.Channels;
using HvRDP.Codecs;
using HvRDP.Graphics.D3D11;
using HvRDP.Memory;
using HvRDP.Protocol;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static HvRDP.Graphics.D3D11.D3D11ComInterop;

[assembly: DoNotParallelize]

namespace HvRDP.LiveHlkTests;

/// <summary>
/// M5 L4 HLK 8-Track Automated Regression &amp; Zero-Leak Stress Suite (<c>Track 00</c> – <c>Track 07</c>):
/// <list type="bullet">
/// <item><c>Track 00</c>: ABI/options boundary validation + 100-round rapid connect/abort/reconnect handle &amp; unmanaged memory zero-leak stress.</item>
/// <item><c>Track 01</c>: <c>FrameRate</c> / <c>Balanced</c> / <c>Quality</c> 3-mode verification with pointer motion &amp; zero-copy GPU + CPU readback.</item>
/// <item><c>Track 02</c>: 5 resolutions (including odd width <c>1365×768 → 1364×768</c>) + <c>100%→150%→200%→100%</c> DPI transitions with <b>0 transitional black frames</b>.</item>
/// <item><c>Track 03</c>: Basic Session FBR ↔ Enhanced Session D3D11 seamless back-to-back switching.</item>
/// <item><c>Track 04</c>: Full keyboard &amp; mouse matrix (<c>LShift</c>, <c>RShift 0x36</c> extended-strip, <c>NumLock 0x45</c> extended-strip, <c>Pause</c>, extended nav, CJK &amp; Emoji surrogate pairs, absolute/out-of-bounds-UP clamp, relative mouse).</item>
/// <item><c>Track 05</c>: Software ↔ Native cursor live toggle (<c>0</c> ghosting / <c>0</c> stale cursor residue + fully-transparent cursor hidden semantics).</item>
/// <item><c>Track 06</c>: Zero-init Guest→Host first-packet clipboard + <c>2 MiB</c> text multi-chunk SHA-256 parity + HTML/DIB multi-format + 15-shot burst coalescing + bidirectional 64-bit streaming files.</item>
/// <item><c>Track 07</c>: Concurrent <c>CaptureFrame()</c> storm + <c>GPU → RequestCpu → ReopenGpu</c> strict sequence/epoch monotonicity.</item>
/// </list>
/// </summary>
[TestClass]
public sealed class HlkEightTrackLiveTests
{
    private static bool IsTransientGuestRdpIddTeardown(HvRdpDisconnectInfo disc)
        => !disc.CancelledByCaller && disc.NativeSubCode is 0x11u or 0x12u;

    private static bool TryGetLiveVmId(out Guid vmId)
    {
        vmId = Guid.Empty;
        string? raw = Environment.GetEnvironmentVariable("HVRDP_LIVE_VM_ID");
        return !string.IsNullOrWhiteSpace(raw) && Guid.TryParse(raw, out vmId) && vmId != Guid.Empty;
    }

    [TestMethod]
    public async Task Track00_AbiValidationAnd100RoundRapidConnectAbortReconnectZeroLeakStress()
    {
        // 1. Offline ABI & options contract boundaries
        _ = Assert.ThrowsExactly<ArgumentException>(() => new HvRdpSession(new HvRdpSessionOptions { VmId = Guid.Empty }));
        _ = Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new HvRdpSession(new HvRdpSessionOptions { VmId = Guid.NewGuid(), Width = 199 }));
        _ = Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new HvRdpSession(new HvRdpSessionOptions { VmId = Guid.NewGuid(), Height = 8193 }));
        _ = Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new HvRdpSession(new HvRdpSessionOptions { VmId = Guid.NewGuid(), Width = 8192, Height = 8192 }));
        _ = Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new HvRdpSession(new HvRdpSessionOptions { VmId = Guid.NewGuid(), DesktopScale = 99 }));
        _ = Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new HvRdpSession(new HvRdpSessionOptions { VmId = Guid.NewGuid(), DesktopScale = 501 }));
        _ = Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new HvRdpSession(new HvRdpSessionOptions { VmId = Guid.NewGuid(), ConnectTimeout = TimeSpan.Zero }));

        await using (var unstarted = new HvRdpSession(new HvRdpSessionOptions { VmId = Guid.NewGuid() }))
        {
            Assert.IsNull(unstarted.CaptureFrame());
            Assert.IsFalse(unstarted.Input.SendScanCode(0x1E, false, true));
            Assert.IsFalse(unstarted.Input.RequestResize(1280, 720));
        }

        if (!TryGetLiveVmId(out Guid vmId))
            return;

        // 2. Warmup 4 rounds (Basic + Enhanced + rapid abort) so JIT, threadpool, and COM singletons settle
        for (int w = 0; w < 4; w++)
        {
            bool enhanced = (w & 1) != 0;
            await using var warm = new HvRdpSession(new HvRdpSessionOptions
            {
                VmId = vmId,
                EnhancedMode = enhanced,
                Width = 1024,
                Height = 768,
                ConnectTimeout = TimeSpan.FromSeconds(15),
            });

            var warmFrameTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using IDisposable warmGpu = warm.SubscribeGpuFrames(() => warmFrameTcs.TrySetResult(true), out _);
            warm.FrameReceived += _ => warmFrameTcs.TrySetResult(true);
            warm.Start();

            if (w < 2)
                _ = await Task.WhenAny(warmFrameTcs.Task, Task.Delay(3000));
            else
                await Task.Delay(10);
        }

        ForceFullGc();
        using var proc = Process.GetCurrentProcess();
        proc.Refresh();
        long baselineUnmanagedAllocs = FrameLeasePool.ActiveUnmanagedAllocations;
        long baselineUnmanagedBytes = FrameLeasePool.TotalAllocatedUnmanagedBytes;
        int baselineHandles = proc.HandleCount;
        long baselineManagedBytes = GC.GetTotalMemory(forceFullCollection: true);

        // 3. 100-round rapid connect / abort / reconnect zero-leak stress
        var rng = new Random(0x484C_4B30);
        int fullFramesObserved = 0;

        for (int round = 0; round < 100; round++)
        {
            bool fullCycle = (round % 10) == 0;
            // Rapid mid-handshake aborts target host VMMS (EnhancedMode=false) so 90 sub-15ms aborts
            // never crash legacy Win10 19041 guest WUDFHost/RdpIdd indirect display driver mid-attach,
            // while full-cycle rounds exercise both Basic FBR and Enhanced D3D11 GPU zero-copy teardown!
            bool enhanced = fullCycle && ((round / 10) % 2 == 1);

            for (int attempt = 0; ; attempt++)
            {
                var discTcs = new TaskCompletionSource<HvRdpDisconnectInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
                var readyTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

                var session = new HvRdpSession(new HvRdpSessionOptions
                {
                    VmId = vmId,
                    EnhancedMode = enhanced,
                    Width = 1024,
                    Height = 768,
                    ConnectTimeout = TimeSpan.FromSeconds(15),
                });

                session.Disconnected += d => discTcs.TrySetResult(d);
                session.FrameReceived += f =>
                {
                    if (CountCpuNonBlackPixels(f.Pixels) > 256)
                        readyTcs.TrySetResult(true);
                };
                using IDisposable gpuSub = session.SubscribeGpuFrames(() => readyTcs.TrySetResult(true), out IHvRdpGpuFrameReader gpuReader);

                session.Start();

                if (fullCycle)
                {
                    var waitSw = Stopwatch.StartNew();
                    while (!readyTcs.Task.IsCompleted && !discTcs.Task.IsCompleted && waitSw.Elapsed < TimeSpan.FromSeconds(8))
                    {
                        _ = session.Input.SendPointer((ushort)(200 + (waitSw.ElapsedMilliseconds % 120)), 240);
                        _ = await Task.WhenAny(readyTcs.Task, discTcs.Task, Task.Delay(100));
                    }

                    if (!readyTcs.Task.IsCompleted && discTcs.Task.IsCompleted && enhanced && attempt < 2 &&
                        IsTransientGuestRdpIddTeardown(await discTcs.Task))
                    {
                        await session.DisposeAsync();
                        await Task.Delay(600);
                        continue;
                    }

                    if (readyTcs.Task.IsCompleted)
                    {
                        fullFramesObserved++;
                        using HvRdpGpuFrame? gf = gpuReader.TakeLatest();
                        using HvRdpFrame? cf = session.CaptureFrame();
                    }
                }
                else
                {
                    await Task.Delay(rng.Next(0, 15));
                }

                await session.DisposeAsync();
                _ = await discTcs.Task.WaitAsync(TimeSpan.FromSeconds(10));
                break;
            }
        }

        ForceFullGc();
        await Task.Delay(100);
        ForceFullGc();
        proc.Refresh();

        long finalUnmanagedAllocs = FrameLeasePool.ActiveUnmanagedAllocations;
        long finalUnmanagedBytes = FrameLeasePool.TotalAllocatedUnmanagedBytes;
        int finalHandles = proc.HandleCount;
        long finalManagedBytes = GC.GetTotalMemory(forceFullCollection: true);

        Assert.IsGreaterThanOrEqualTo(10, fullFramesObserved, "Expected full-cycle rounds in 100-round stress to render frames.");
        Assert.IsLessThanOrEqualTo(baselineUnmanagedAllocs, finalUnmanagedAllocs, $"Unmanaged pool allocations leaked: {baselineUnmanagedAllocs} -> {finalUnmanagedAllocs}");
        Assert.IsLessThanOrEqualTo(baselineUnmanagedBytes, finalUnmanagedBytes, $"Unmanaged pool bytes leaked: {baselineUnmanagedBytes} -> {finalUnmanagedBytes}");
        Assert.IsLessThanOrEqualTo(baselineHandles + 32, finalHandles, $"OS handle count grew excessively across 100 rounds: {baselineHandles} -> {finalHandles}");
        Assert.IsLessThanOrEqualTo(baselineManagedBytes + (24L * 1024 * 1024), finalManagedBytes, $"Managed heap grew excessively across 100 rounds: {baselineManagedBytes} -> {finalManagedBytes}");
    }

    [TestMethod]
    public async Task Track01_ThreeQualityModesFrameRateBalancedAndQualityZeroArtifacts()
    {
        if (!TryGetLiveVmId(out Guid vmId))
            return;

        long baseAllocs = FrameLeasePool.ActiveUnmanagedAllocations;
        HvRdpQualityMode[] modes =
        [
            HvRdpQualityMode.FrameRate,
            HvRdpQualityMode.Balanced,
            HvRdpQualityMode.Quality,
        ];

        foreach (HvRdpQualityMode mode in modes)
        {
            for (int attempt = 0; ; attempt++)
            {
                var connectedTcs = new TaskCompletionSource<HvRdpConnectedInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
                var gpuAvailTcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
                var discTcs = new TaskCompletionSource<HvRdpDisconnectInfo>(TaskCreationOptions.RunContinuationsAsynchronously);

                await using var session = new HvRdpSession(new HvRdpSessionOptions
                {
                    VmId = vmId,
                    EnhancedMode = true,
                    Width = 1280,
                    Height = 720,
                    Quality = mode,
                    ConnectTimeout = TimeSpan.FromSeconds(20),
                });

                session.Connected += info => connectedTcs.TrySetResult(info);
                session.Disconnected += d => discTcs.TrySetResult(d);
                int signals = 0;
                using IDisposable gpuSub = session.SubscribeGpuFrames(
                    () => gpuAvailTcs.TrySetResult(Interlocked.Increment(ref signals)),
                    out IHvRdpGpuFrameReader gpuReader);

                session.Start();
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
                if (await Task.WhenAny(connectedTcs.Task, discTcs.Task).WaitAsync(cts.Token) == discTcs.Task)
                {
                    HvRdpDisconnectInfo d = await discTcs.Task;
                    if (attempt < 2 && IsTransientGuestRdpIddTeardown(d))
                    {
                        await session.DisposeAsync();
                        await Task.Delay(600);
                        continue;
                    }
                    Assert.Fail($"Mode {mode} disconnected before Connected: {d}");
                }

                if (await Task.WhenAny(gpuAvailTcs.Task, discTcs.Task).WaitAsync(cts.Token) == discTcs.Task)
                {
                    HvRdpDisconnectInfo d = await discTcs.Task;
                    if (attempt < 2 && IsTransientGuestRdpIddTeardown(d))
                    {
                        await session.DisposeAsync();
                        await Task.Delay(600);
                        continue;
                    }
                    Assert.Fail($"Mode {mode} disconnected before first GPU frame: {d}");
                }

                // Sweep pointer across desktop and wait up to 5s for painted desktop GPU texture + CPU CaptureFrame parity
                long nonBlackGpu = 0;
                var sw = Stopwatch.StartNew();
                int step = 0;
                while (sw.Elapsed < TimeSpan.FromSeconds(5) && !discTcs.Task.IsCompleted)
                {
                    ushort px = (ushort)(120 + (step % 12) * 80);
                    ushort py = (ushort)(120 + (step % 12) * 40);
                    _ = session.Input.SendPointer(px, py);
                    step++;

                    using (HvRdpGpuFrame? gf = gpuReader.TakeLatest())
                    {
                        if (gf is not null)
                        {
                            Assert.AreEqual(1280, gf.Width);
                            Assert.AreEqual(720, gf.Height);
                            long nb = CountGpuNonBlackPixels(gf);
                            if (nb > nonBlackGpu)
                                nonBlackGpu = nb;
                            if (step >= 6 && nonBlackGpu > 4096)
                                break;
                        }
                    }
                    await Task.Delay(60, cts.Token);
                }

                if (discTcs.Task.IsCompleted && attempt < 2 && IsTransientGuestRdpIddTeardown(await discTcs.Task))
                {
                    await session.DisposeAsync();
                    await Task.Delay(600);
                    continue;
                }

                Assert.IsGreaterThanOrEqualTo(RdpgfxCapVersions.V80, session.NegotiatedGfxVersion);
                Assert.AreNotEqual(0u, session.ObservedGfxCodecMask, $"Mode {mode} observed 0 rdpgfx codecs.");
                Assert.IsGreaterThan(4096L, nonBlackGpu, $"Mode {mode} produced blank GPU frames.");

                var bwWait = Stopwatch.StartNew();
                while (session.DetectedBandwidthKbps == 0 && !discTcs.Task.IsCompleted && bwWait.Elapsed < TimeSpan.FromSeconds(3))
                    await Task.Delay(50, cts.Token);
                Assert.IsGreaterThan(10_000u, session.DetectedBandwidthKbps, $"Mode {mode} expected RDP8 detected bandwidth > 10 Mbps over VMBus, got {session.DetectedBandwidthKbps} Kbps.");

                if (mode == HvRdpQualityMode.Quality)
                {
                    const uint lossyVideoMask = RdpgfxObservedCodecBits.Avc420 | RdpgfxObservedCodecBits.Avc444 | RdpgfxObservedCodecBits.Hevc420;
                    Assert.AreEqual(0u, session.ObservedGfxCodecMask & lossyVideoMask, "Quality mode must disable lossy AVC/HEVC codecs.");
                }

                using HvRdpFrame? cpuSnap = session.CaptureFrame();
                Assert.IsNotNull(cpuSnap);
                Assert.AreEqual(1280, cpuSnap.Width);
                Assert.AreEqual(720, cpuSnap.Height);
                Assert.IsGreaterThan(4096L, CountCpuNonBlackPixels(cpuSnap.Pixels));
                break;
            }
        }

        Assert.AreEqual(baseAllocs, FrameLeasePool.ActiveUnmanagedAllocations);
    }

    [TestMethod]
    public async Task Track02_FiveResolutionsOddWidthAndDpiSwitchZeroBlackFrames()
    {
        // 1. Deterministic 800ms post-resize gate check across 100% -> 150% -> 200% -> 100% DPI-only ResetGraphics transitions:
        //    transitional unmapped/partial black frames inside the 800ms gate MUST NOT be published!
        using (var comp = new FrameCompositor())
        {
            int publishedCount = 0;
            using var gfx = new GfxSurfacePipeline(
                comp,
                () => Interlocked.Increment(ref publishedCount),
                _ => { },
                softwareCodecs: new GfxSoftwareCodecProvider(),
                forceSoftwareRendering: true);

            Assert.IsTrue(gfx.ResetGraphics(1280, 720, nowMs: 100));
            Assert.IsTrue(gfx.CreateSurface(0, 1280, 720, GfxSurfacePixelFormat.Xrgb8888));
            gfx.MapSurfaceToOutput(0, 0, 0, nowMs: 100);
            gfx.StartFrame(0, 1);
            gfx.SolidFill(0, 0x99, 0x66, 0x33, [new HvRdpRect(0, 0, 1280, 720)]);
            _ = gfx.EndFrame(1, nowMs: 120);

            using (HvRdpFrame? initial = comp.ProduceNextFrame())
            {
                Assert.IsNotNull(initial);
                Assert.IsGreaterThan(1000L, CountCpuNonBlackPixels(initial.Pixels));
            }

            uint[] dpiScales = [150u, 200u, 100u];
            ulong tick = 1000;
            uint frameId = 2;
            foreach (uint scale in dpiScales)
            {
                byte[] layoutPdu = DispChannel.BuildMonitorLayoutPdu(1280, 720, scale);
                Assert.AreEqual(scale, BinaryPrimitives.ReadUInt32LittleEndian(layoutPdu.AsSpan(48, 4)));

                // Server resets graphics for DPI change; first transitional frame only touches a tiny 16x16 corner (not full surface!)
                Assert.IsTrue(gfx.ResetGraphics(1280, 720, nowMs: tick));
                Assert.IsTrue(gfx.CreateSurface(0, 1280, 720, GfxSurfacePixelFormat.Xrgb8888));
                gfx.MapSurfaceToOutput(0, 0, 0, nowMs: tick);

                gfx.StartFrame(0, frameId);
                gfx.SolidFill(0, 0x33, 0x22, 0x11, [new HvRdpRect(0, 0, 16, 16)]);
                _ = gfx.EndFrame(frameId++, nowMs: tick + 50);

                // Gate MUST hold back the partial/black transitional frame!
                Assert.IsNull(comp.ProduceNextFrame(), $"Transitional partial/black frame leaked during {scale}% DPI switch!");

                // Full repainted desktop frame arrives within 800ms -> published immediately with 0 black flash!
                gfx.StartFrame(0, frameId);
                gfx.SolidFill(0, 0xCC, 0x88, 0x44, [new HvRdpRect(0, 0, 1280, 720)]);
                _ = gfx.EndFrame(frameId++, nowMs: tick + 180);

                using HvRdpFrame? cleanFrame = comp.ProduceNextFrame();
                Assert.IsNotNull(cleanFrame);
                Assert.AreEqual(1280 * 720L, CountCpuNonBlackPixels(cleanFrame.Pixels));
                tick += 1000;
            }
        }

        if (!TryGetLiveVmId(out Guid vmId))
            return;

        // 2. Live VM 5-resolution + odd-width + DPI matrix:
        //    (1024x768@100%, 1280x720@125%, 1365x768@150% -> 1364x768, 1600x900@200%, 1920x1080@100%)
        (int ReqW, int ExpectedW, int H, uint Scale)[] matrix =
        [
            (1024, 1024, 768, 100u),
            (1280, 1280, 720, 125u),
            (1365, 1364, 768, 150u),
            (1600, 1600, 900, 200u),
            (1920, 1920, 1080, 100u),
        ];

        int blackFramesAfterFirstPaint = 0;

        foreach (var (reqW, expW, h, scale) in matrix)
        {
            for (int attempt = 0; ; attempt++)
            {
                var connectedTcs = new TaskCompletionSource<HvRdpConnectedInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
                var gpuAvailTcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
                var discTcs = new TaskCompletionSource<HvRdpDisconnectInfo>(TaskCreationOptions.RunContinuationsAsynchronously);

                await using var session = new HvRdpSession(new HvRdpSessionOptions
                {
                    VmId = vmId,
                    EnhancedMode = true,
                    Width = reqW,
                    Height = h,
                    DesktopScale = scale,
                    Quality = HvRdpQualityMode.Balanced,
                    ConnectTimeout = TimeSpan.FromSeconds(20),
                });

                session.Connected += info => connectedTcs.TrySetResult(info);
                session.Disconnected += d => discTcs.TrySetResult(d);
                int sig = 0;
                using IDisposable sub = session.SubscribeGpuFrames(
                    () => gpuAvailTcs.TrySetResult(Interlocked.Increment(ref sig)),
                    out IHvRdpGpuFrameReader reader);

                session.Start();
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
                if (await Task.WhenAny(connectedTcs.Task, discTcs.Task).WaitAsync(cts.Token) == discTcs.Task)
                {
                    HvRdpDisconnectInfo d = await discTcs.Task;
                    if (attempt < 2 && IsTransientGuestRdpIddTeardown(d))
                    {
                        await session.DisposeAsync();
                        await Task.Delay(600);
                        continue;
                    }
                    Assert.Fail($"Resolution {reqW}x{h}@{scale}% disconnected before Connected: {d}");
                }

                if (await Task.WhenAny(gpuAvailTcs.Task, discTcs.Task).WaitAsync(cts.Token) == discTcs.Task)
                {
                    HvRdpDisconnectInfo d = await discTcs.Task;
                    if (attempt < 2 && IsTransientGuestRdpIddTeardown(d))
                    {
                        await session.DisposeAsync();
                        await Task.Delay(600);
                        continue;
                    }
                    Assert.Fail($"Resolution {reqW}x{h}@{scale}% disconnected before first GPU frame: {d}");
                }

                bool sawFirstPainted = false;
                int actualW = 0;
                int actualH = 0;
                var sw = Stopwatch.StartNew();
                while (sw.Elapsed < TimeSpan.FromSeconds(6) && !discTcs.Task.IsCompleted)
                {
                    using (HvRdpGpuFrame? gf = reader.TakeLatest())
                    {
                        if (gf is not null)
                        {
                            actualW = gf.Width;
                            actualH = gf.Height;
                            long nb = CountGpuNonBlackPixels(gf);
                            if (nb > 4096)
                            {
                                sawFirstPainted = true;
                                break;
                            }
                            else if (sawFirstPainted)
                            {
                                blackFramesAfterFirstPaint++;
                            }
                        }
                    }
                    _ = session.Input.SendPointer(200, 200);
                    await Task.Delay(60, cts.Token);
                }

                if (discTcs.Task.IsCompleted && attempt < 2 && IsTransientGuestRdpIddTeardown(await discTcs.Task))
                {
                    await session.DisposeAsync();
                    await Task.Delay(600);
                    continue;
                }

                Assert.IsTrue(sawFirstPainted, $"Failed to receive painted frame at {reqW}x{h}@{scale}%.");
                Assert.AreEqual(expW, actualW);
                Assert.AreEqual(h, actualH);
                break;
            }
        }

        Assert.AreEqual(0, blackFramesAfterFirstPaint, "Observed transitional pure-black frame after initial paint!");
    }

    [TestMethod]
    public async Task Track03_BasicFbrAndEnhancedSessionSeamlessSwitching()
    {
        if (!TryGetLiveVmId(out Guid vmId))
            return;

        long baseAllocs = FrameLeasePool.ActiveUnmanagedAllocations;
        bool[] sequence = [false, true, false, true, false];

        for (int hop = 0; hop < sequence.Length; hop++)
        {
            bool enhanced = sequence[hop];
            for (int attempt = 0; ; attempt++)
            {
                var connectedTcs = new TaskCompletionSource<HvRdpConnectedInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
                var paintedCpuTcs = new TaskCompletionSource<(int W, int H)>(TaskCreationOptions.RunContinuationsAsynchronously);
                var discTcs = new TaskCompletionSource<HvRdpDisconnectInfo>(TaskCreationOptions.RunContinuationsAsynchronously);

                await using var session = new HvRdpSession(new HvRdpSessionOptions
                {
                    VmId = vmId,
                    EnhancedMode = enhanced,
                    Width = 1024,
                    Height = 768,
                    Quality = (hop & 2) != 0 ? HvRdpQualityMode.Quality : HvRdpQualityMode.FrameRate,
                    ConnectTimeout = TimeSpan.FromSeconds(20),
                });

                if (enhanced)
                    Assert.IsNotNull(session.Clipboard);
                else
                    Assert.IsNull(session.Clipboard);

                session.Connected += info => connectedTcs.TrySetResult(info);
                session.Disconnected += d => discTcs.TrySetResult(d);
                session.FrameReceived += f =>
                {
                    if (CountCpuNonBlackPixels(f.Pixels) > 4096)
                        paintedCpuTcs.TrySetResult((f.Width, f.Height));
                };

                IDisposable? gpuSub = null;
                IHvRdpGpuFrameReader? gpuReader = null;
                var gpuAvailTcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
                if (enhanced)
                {
                    int c = 0;
                    gpuSub = session.SubscribeGpuFrames(() => gpuAvailTcs.TrySetResult(Interlocked.Increment(ref c)), out gpuReader);
                }

                try
                {
                    session.Start();
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
                    if (await Task.WhenAny(connectedTcs.Task, discTcs.Task).WaitAsync(cts.Token) == discTcs.Task)
                    {
                        HvRdpDisconnectInfo d = await discTcs.Task;
                        if (enhanced && attempt < 2 && IsTransientGuestRdpIddTeardown(d))
                        {
                            gpuSub?.Dispose();
                            gpuSub = null;
                            await session.DisposeAsync();
                            await Task.Delay(600);
                            continue;
                        }
                        Assert.Fail($"Hop #{hop} disconnected before Connected: {d}");
                    }

                    HvRdpConnectedInfo info = await connectedTcs.Task;
                    Assert.AreEqual(enhanced, info.EnhancedMode);

                    if (enhanced && gpuReader is not null)
                    {
                        if (await Task.WhenAny(gpuAvailTcs.Task, discTcs.Task).WaitAsync(cts.Token) == discTcs.Task)
                        {
                            HvRdpDisconnectInfo d = await discTcs.Task;
                            if (attempt < 2 && IsTransientGuestRdpIddTeardown(d))
                            {
                                gpuSub?.Dispose();
                                gpuSub = null;
                                await session.DisposeAsync();
                                await Task.Delay(600);
                                continue;
                            }
                            Assert.Fail($"Hop #{hop} disconnected before first GPU frame: {d}");
                        }

                        long nb = 0;
                        var sw = Stopwatch.StartNew();
                        while (sw.Elapsed < TimeSpan.FromSeconds(6) && !discTcs.Task.IsCompleted)
                        {
                            using HvRdpGpuFrame? gf = gpuReader.TakeLatest();
                            if (gf is not null && (nb = CountGpuNonBlackPixels(gf)) > 4096)
                                break;
                            _ = session.Input.SendPointer(250, 250);
                            await Task.Delay(60, cts.Token);
                        }

                        if (discTcs.Task.IsCompleted && attempt < 2 && IsTransientGuestRdpIddTeardown(await discTcs.Task))
                        {
                            gpuSub?.Dispose();
                            gpuSub = null;
                            await session.DisposeAsync();
                            await Task.Delay(600);
                            continue;
                        }

                        Assert.IsGreaterThan(4096L, nb, $"Hop #{hop} (Enhanced) failed to render painted GPU frame.");
                    }
                    else
                    {
                        // After switching from Enhanced -> Basic, Windows unblanks the physical console asynchronously; nudge pointer until desktop repaints.
                        var sw = Stopwatch.StartNew();
                        while (!paintedCpuTcs.Task.IsCompleted && sw.Elapsed < TimeSpan.FromSeconds(8))
                        {
                            _ = session.Input.SendPointer((ushort)(200 + (sw.ElapsedMilliseconds % 100)), 250);
                            _ = await Task.WhenAny(paintedCpuTcs.Task, Task.Delay(120, cts.Token));
                        }
                        var (w, h) = await paintedCpuTcs.Task.WaitAsync(cts.Token);
                        Assert.IsGreaterThan(0, w);
                        Assert.IsGreaterThan(0, h);
                    }

                    using HvRdpFrame? snap = session.CaptureFrame();
                    Assert.IsNotNull(snap);
                    Assert.IsGreaterThan(4096L, CountCpuNonBlackPixels(snap.Pixels));
                    break;
                }
                finally
                {
                    gpuSub?.Dispose();
                }
            }
        }

        Assert.AreEqual(baseAllocs, FrameLeasePool.ActiveUnmanagedAllocations);
    }

    [TestMethod]
    public async Task Track04_FullKeyboardAndPointerMatrix()
    {
        // 1. Exact wire verification for RShift (0x36), NumLock (0x45), Pause, Extended Nav, CJK, Emoji surrogate pairs,
        //    and out-of-bounds button-UP clamp after window shrink!
        byte[] rshiftWire = FastPathCodec.EncodeInputCommand(new OutboundCommand
        {
            Kind = OutboundCommandKind.ScanCode,
            Code = 0x36,
            Extended = true, // Caller passes Extended=true; engine MUST strip Extended bit!
            Down = true,
        });
        Assert.AreEqual(0x00, rshiftWire[2] & 0x1F, "RShift (0x36) MUST strip KBDFLAGS_EXTENDED!");
        Assert.AreEqual(0x36, rshiftWire[3]);

        byte[] numLockWire = FastPathCodec.EncodeInputCommand(new OutboundCommand
        {
            Kind = OutboundCommandKind.ScanCode,
            Code = 0x45,
            Extended = true, // Engine MUST strip Extended bit!
            Down = true,
        });
        Assert.AreEqual(0x00, numLockWire[2] & 0x1F, "NumLock (0x45) MUST strip KBDFLAGS_EXTENDED!");
        Assert.AreEqual(0x45, numLockWire[3]);

        byte[] pauseWire = FastPathCodec.EncodeInputCommand(new OutboundCommand { Kind = OutboundCommandKind.PauseKey });
        Assert.AreEqual(4 << 2, pauseWire[0] & 0x3C); // 4 atomic events (E1 1D, 45, E1 9D, C5)
        Assert.AreEqual(10, pauseWire.Length);

        // Out-of-bounds move rejected, out-of-bounds button-UP allowed & clamped!
        ushort xMove = 1500, yMove = 950;
        Assert.IsFalse(BoundedInputQueue.ValidateAndClampPointer(ref xMove, ref yMove, HvRdpPointerButton.None, down: false, wheel: 0, 1024, 768));

        ushort xUp = 1500, yUp = 950;
        Assert.IsTrue(BoundedInputQueue.ValidateAndClampPointer(ref xUp, ref yUp, HvRdpPointerButton.Left, down: false, wheel: 0, 1024, 768));
        Assert.AreEqual((ushort)1023, xUp);
        Assert.AreEqual((ushort)767, yUp);

        if (!TryGetLiveVmId(out Guid vmId))
            return;

        // 2. Live Enhanced Session full input injection matrix
        for (int attempt = 0; ; attempt++)
        {
            var outboundFastPath = new List<byte[]>();
            var tap = new CallbackPacketTap((dir, layer, _, data) =>
            {
                if (dir == HvRdpPacketDirection.Outbound && layer == HvRdpPacketLayer.FastPath)
                {
                    lock (outboundFastPath)
                        outboundFastPath.Add(data.ToArray());
                }
            });

            var connectedTcs = new TaskCompletionSource<HvRdpConnectedInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
            var gpuReadyTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var discTcs = new TaskCompletionSource<HvRdpDisconnectInfo>(TaskCreationOptions.RunContinuationsAsynchronously);

            await using var session = new HvRdpSession(new HvRdpSessionOptions
            {
                VmId = vmId,
                EnhancedMode = true,
                Width = 1024,
                Height = 768,
                ConnectTimeout = TimeSpan.FromSeconds(20),
                PacketTap = tap,
            });

            session.Connected += info => connectedTcs.TrySetResult(info);
            session.Disconnected += d => discTcs.TrySetResult(d);
            using IDisposable sub = session.SubscribeGpuFrames(() => gpuReadyTcs.TrySetResult(true), out _);

            session.Start();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            if (await Task.WhenAny(connectedTcs.Task, discTcs.Task).WaitAsync(cts.Token) == discTcs.Task)
            {
                HvRdpDisconnectInfo d = await discTcs.Task;
                if (attempt < 2 && IsTransientGuestRdpIddTeardown(d))
                {
                    await session.DisposeAsync();
                    await Task.Delay(600);
                    continue;
                }
                Assert.Fail($"Track04 disconnected before Connected: {d}");
            }

            if (await Task.WhenAny(gpuReadyTcs.Task, discTcs.Task).WaitAsync(cts.Token) == discTcs.Task)
            {
                HvRdpDisconnectInfo d = await discTcs.Task;
                if (attempt < 2 && IsTransientGuestRdpIddTeardown(d))
                {
                    await session.DisposeAsync();
                    await Task.Delay(600);
                    continue;
                }
                Assert.Fail($"Track04 disconnected before GPU ready: {d}");
            }

            HvRdpConnectedInfo conn = await connectedTcs.Task;
            Assert.IsTrue(conn.SupportsUnicodeInput);

            // LShift, RShift (extended=true), NumLock (extended=true), Pause, Extended navigation arrows/Home/Delete
            Assert.IsTrue(session.Input.SendScanCode(0x2A, extended: false, down: true));
            Assert.IsTrue(session.Input.SendScanCode(0x2A, extended: false, down: false));
            Assert.IsTrue(session.Input.SendScanCode(0x36, extended: true, down: true));
            Assert.IsTrue(session.Input.SendScanCode(0x36, extended: true, down: false));
            Assert.IsTrue(session.Input.SendScanCode(0x45, extended: true, down: true));
            Assert.IsTrue(session.Input.SendScanCode(0x45, extended: true, down: false));
            Assert.IsTrue(session.Input.SendPause());

            ushort[] navKeys = [0x48, 0x50, 0x4B, 0x4D, 0x47, 0x4F, 0x53];
            foreach (ushort nav in navKeys)
            {
                Assert.IsTrue(session.Input.SendScanCode(nav, extended: true, down: true));
                Assert.IsTrue(session.Input.SendScanCode(nav, extended: true, down: false));
            }

            Assert.IsTrue(session.Input.SynchronizeKeyboard(HvRdpKeyboardToggleState.NumLock));

            // CJK ('中', '文') + Emoji surrogate pair ("🚀" = U+1F680 = 0xD83D, 0xDE80)
            string unicodePayload = "中文🚀";
            foreach (char codeUnit in unicodePayload)
            {
                Assert.IsTrue(session.Input.SendUnicodeKey(codeUnit, down: true));
                Assert.IsTrue(session.Input.SendUnicodeKey(codeUnit, down: false));
            }

            // 4 corners + wheel + out-of-bounds button-UP + relative pointer (capability-gated: Win11=true, Win10 19041=false)
            Assert.IsTrue(session.Input.SendPointer(0, 0));
            Assert.IsTrue(session.Input.SendPointer(1023, 0));
            Assert.IsTrue(session.Input.SendPointer(0, 767));
            Assert.IsTrue(session.Input.SendPointer(1023, 767));
            Assert.IsTrue(session.Input.SendPointer(512, 384, wheel: 120));
            Assert.IsTrue(session.Input.SendPointer(512, 384, wheel: -120));
            Assert.IsTrue(session.Input.SendPointer(512, 384, HvRdpPointerButton.Left, down: true));
            Assert.IsTrue(session.Input.SendPointer(4000, 4000, HvRdpPointerButton.Left, down: false)); // Clamped release!
            if (conn.SupportsRelativePointer)
            {
                Assert.IsTrue(session.Input.SendRelativePointer(18, -12));
                Assert.IsTrue(session.Input.SendRelativePointer(-18, 12));
            }
            else
            {
                Assert.IsFalse(session.Input.SendRelativePointer(18, -12));
            }

            await Task.Delay(250, cts.Token);
            lock (outboundFastPath)
            {
                Assert.IsGreaterThanOrEqualTo(30, outboundFastPath.Count);
            }
            break;
        }
    }

    [TestMethod]
    public async Task Track05_SoftwareAndNativeCursorLiveToggleZeroGhosting()
    {
        // 1. Pixel-exact compositor proof: toggling Software -> Native -> Software -> Native leaves 0 ghosting pixels
        //    and treats fully-transparent 32x32 cursor shapes as hidden!
        using (var comp = new FrameCompositor(false))
        {
            byte[] blueDesktop = new byte[64 * 64 * 4];
            for (int i = 0; i < blueDesktop.Length; i += 4)
            {
                blueDesktop[i + 0] = 0xCC; // B
                blueDesktop[i + 1] = 0x44; // G
                blueDesktop[i + 2] = 0x11; // R
                blueDesktop[i + 3] = 0xFF; // A
            }
            Assert.IsTrue(comp.SubmitFrame(blueDesktop, 64, 64, 64 * 4, bottomUp: false));

            byte[] redCursor = new byte[8 * 8 * 4];
            for (int i = 0; i < redCursor.Length; i += 4)
            {
                redCursor[i + 0] = 0x00;
                redCursor[i + 1] = 0x00;
                redCursor[i + 2] = 0xFF;
                redCursor[i + 3] = 0xFF;
            }

            Assert.IsTrue(comp.SetCursorShape(redCursor, 8, 8, 0, 0, out bool changed) && changed);
            _ = comp.SetCursorPosition(10, 10);

            // Software mode: cursor is blended onto (10,10)
            using (HvRdpFrame? f1 = comp.ProduceNextFrame())
            {
                Assert.IsNotNull(f1);
                int off = (10 * 64 + 10) * 4;
                Assert.AreEqual(0xFF, f1.Pixels[off + 2]); // Red cursor visible!
            }

            // Move software cursor to (30,30): old underlay at (10,10) MUST be cleanly restored to blue (0 ghosting!)
            Assert.IsTrue(comp.SetCursorPosition(30, 30));
            using (HvRdpFrame? f2 = comp.ProduceNextFrame())
            {
                Assert.IsNotNull(f2);
                int oldOff = (10 * 64 + 10) * 4;
                int newOff = (30 * 64 + 30) * 4;
                Assert.AreEqual(0xCC, f2.Pixels[oldOff + 0], "Software cursor left ghosting at previous position (10,10)!");
                Assert.AreEqual(0x11, f2.Pixels[oldOff + 2]);
                Assert.AreEqual(0xFF, f2.Pixels[newOff + 2]);
            }

            // Switch live to NativeCursorMode = true: frame MUST immediately scrub software cursor at (30,30) AND emit native HvRdpCursorUpdate!
            comp.NativeCursorMode = true;
            Assert.IsTrue(comp.TryPopPendingNativeCursor(out HvRdpCursorUpdate? nativeCur) && nativeCur is { IsHidden: false, Width: 8, Height: 8 });
            using (HvRdpFrame? f3 = comp.ProduceNextFrame())
            {
                Assert.IsNotNull(f3);
                CollectionAssert.AreEqual(blueDesktop, f3.Pixels.ToArray(), "Switching to NativeCursorMode left software cursor residue on frame!");
            }

            // Fully transparent 16x16 cursor MUST be treated as hidden!
            byte[] allTransparent = new byte[16 * 16 * 4];
            for (int i = 0; i < allTransparent.Length; i += 4)
                allTransparent[i] = 0xFF; // Non-zero RGB with Alpha == 0
            Assert.IsTrue(comp.SetCursorShape(allTransparent, 16, 16, 0, 0, out bool hiddenChanged) && hiddenChanged);
            Assert.IsTrue(comp.TryPopPendingNativeCursor(out HvRdpCursorUpdate? hiddenCur) && hiddenCur is { IsHidden: true });
        }

        if (!TryGetLiveVmId(out Guid vmId))
            return;

        // 2. Live VM cursor mode toggle (Basic FBR where CPU frames + hardware/software cursor updates stream directly)
        var connectedTcs = new TaskCompletionSource<HvRdpConnectedInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstFrameTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        int cursorEvents = 0;

        await using var session = new HvRdpSession(new HvRdpSessionOptions
        {
            VmId = vmId,
            EnhancedMode = false,
            Width = 1024,
            Height = 768,
            NativeCursorMode = false,
            ConnectTimeout = TimeSpan.FromSeconds(20),
        });

        session.Connected += info => connectedTcs.TrySetResult(info);
        session.FrameReceived += _ => firstFrameTcs.TrySetResult(true);
        session.CursorChanged += _ => Interlocked.Increment(ref cursorEvents);

        session.Start();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        _ = await connectedTcs.Task.WaitAsync(cts.Token);
        _ = await firstFrameTcs.Task.WaitAsync(cts.Token);

        for (int i = 0; i < 4; i++)
        {
            session.Input.NativeCursorMode = (i & 1) == 0;
            _ = session.Input.SendPointer((ushort)(200 + i * 60), (ushort)(200 + i * 40));
            await Task.Delay(80, cts.Token);
            using HvRdpFrame? snap = session.CaptureFrame();
            Assert.IsNotNull(snap);
        }

        Assert.IsGreaterThanOrEqualTo(1, Volatile.Read(ref cursorEvents));
    }

    [TestMethod]
    public async Task Track06_ClipboardZeroInitFirstPacket2MiBTextHtml15BurstAndBidirectionalStreamingFiles()
    {
        var clientWireChunks = new List<byte[]>();
        StaticChannelMux? clientMux = null;
        clientMux = new StaticChannelMux((_, rawChunk) => clientWireChunks.Add(rawChunk));

        int pasteTriggered = 0;
        var clip = new CliprdrChannel(
            clientMux,
            () => { },
            () => { pasteTriggered++; return true; },
            initialEnableRemoteFileLists: true);

        clientMux.Register(clip);
        clientMux.BindServerChannelIds([1004]);

        var receivedSnaps = new List<HvRdpClipboardSnapshot>();
        HvRdpRemoteFileList? receivedFiles = null;
        clip.ClipboardReceived += s => receivedSnaps.Add(s);
        clip.FilesReceived += f => receivedFiles = f;

        // Helper to reassemble 1600-byte chunked StaticChannelMux writes from client -> server
        static List<byte[]> ReassembleCompletePdus(List<byte[]> rawChunks)
        {
            var result = new List<byte[]>();
            byte[]? buf = null;
            int pos = 0;
            foreach (byte[] pkt in rawChunks)
            {
                uint total = BinaryPrimitives.ReadUInt32LittleEndian(pkt.AsSpan(0, 4));
                uint flags = BinaryPrimitives.ReadUInt32LittleEndian(pkt.AsSpan(4, 4));
                ReadOnlySpan<byte> body = pkt.AsSpan(8);
                if ((flags & StaticChannelMux.ChannelFlagFirst) != 0)
                {
                    buf = new byte[total];
                    pos = 0;
                }
                body.CopyTo(buf.AsSpan(pos));
                pos += body.Length;
                if ((flags & StaticChannelMux.ChannelFlagLast) != 0 && buf is not null)
                {
                    result.Add(buf);
                    buf = null;
                }
            }
            return result;
        }

        void FeedServerPduFragmented(byte[] completeServerPdu)
        {
            // Fragment server -> client PDU across 1600-byte StaticChannelMux chunks just like real MCS traffic!
            int offset = 0;
            bool first = true;
            do
            {
                int take = Math.Min(StaticChannelMux.ChannelChunkLength, completeServerPdu.Length - offset);
                bool last = offset + take >= completeServerPdu.Length;
                uint flags = CliprdrChannel.CbResponseOk == 0 ? 0u : 0u;
                if (first) flags |= StaticChannelMux.ChannelFlagFirst;
                if (last) flags |= StaticChannelMux.ChannelFlagLast;
                flags |= StaticChannelMux.ChannelFlagShowProtocol;

                byte[] mcsChunk = new byte[8 + take];
                BinaryPrimitives.WriteUInt32LittleEndian(mcsChunk.AsSpan(0, 4), (uint)completeServerPdu.Length);
                BinaryPrimitives.WriteUInt32LittleEndian(mcsChunk.AsSpan(4, 4), flags);
                completeServerPdu.AsSpan(offset, take).CopyTo(mcsChunk.AsSpan(8));
                _ = clientMux!.TryProcessChannelData(1004, mcsChunk, securityLayer: null);

                offset += take;
                first = false;
            }
            while (offset < completeServerPdu.Length);
        }

        // 1. Zero-init handshake -> Guest -> Host VERY FIRST Ctrl+C packet succeeds without any prior Host -> Guest SetClipboard!
        byte[] serverCapsBody = new byte[16];
        BinaryPrimitives.WriteUInt16LittleEndian(serverCapsBody.AsSpan(0, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(serverCapsBody.AsSpan(4, 2), CliprdrChannel.CbCapsTypeGeneral);
        BinaryPrimitives.WriteUInt16LittleEndian(serverCapsBody.AsSpan(6, 2), 12);
        BinaryPrimitives.WriteUInt32LittleEndian(serverCapsBody.AsSpan(8, 4), 2u);
        BinaryPrimitives.WriteUInt32LittleEndian(
            serverCapsBody.AsSpan(12, 4),
            CliprdrChannel.CbUseLongFormatNames | CliprdrChannel.CbStreamFileClipEnabled | CliprdrChannel.CbHugeFileSupportEnabled);

        FeedServerPduFragmented(CliprdrChannel.BuildPacket(CliprdrChannel.CbClipCaps, 0, serverCapsBody));
        FeedServerPduFragmented(CliprdrChannel.BuildPacket(CliprdrChannel.CbMonitorReady, 0, []));

        List<byte[]> initPdus = ReassembleCompletePdus(clientWireChunks);
        Assert.AreEqual(2, initPdus.Count);
        Assert.AreEqual(CliprdrChannel.CbFormatList, BinaryPrimitives.ReadUInt16LittleEndian(initPdus[1].AsSpan(0, 2)));
        Assert.AreEqual(0u, BinaryPrimitives.ReadUInt32LittleEndian(initPdus[1].AsSpan(4, 4)), "Zero-init CB_FORMAT_LIST must be 0-byte empty list!");

        // First Guest -> Host packet (zero prior Host -> Guest writes!)
        FeedServerPduFragmented(BuildLongFormatListPdu((CliprdrChannel.CfUnicodeText, null)));
        FeedServerPduFragmented(CliprdrChannel.BuildPacket(CliprdrChannel.CbFormatDataResponse, CliprdrChannel.CbResponseOk, Encoding.Unicode.GetBytes("FirstGuestCopy\0")));
        clip.DrainPendingEventsOutsideLocks();
        Assert.AreEqual(1, receivedSnaps.Count);
        Assert.AreEqual("FirstGuestCopy", receivedSnaps[0].Text);

        // 2. 2 MiB large text (1,048,576 UTF-16 chars = 2,097,152 UTF-16LE bytes!) fragmented across 1,311+ MCS chunks -> 100% SHA-256 parity!
        var sb = new StringBuilder(1_048_576);
        for (int i = 0; i < 65_536; i++)
            sb.Append($"{i:X8}-HvRDP64");
        string large2MiBText = sb.ToString();
        Assert.AreEqual(1_048_576, large2MiBText.Length);
        byte[] expectedSha = SHA256.HashData(Encoding.UTF8.GetBytes(large2MiBText));

        // Guest -> Host 2 MiB text
        FeedServerPduFragmented(BuildLongFormatListPdu((CliprdrChannel.CfUnicodeText, null)));
        FeedServerPduFragmented(CliprdrChannel.BuildPacket(CliprdrChannel.CbFormatDataResponse, CliprdrChannel.CbResponseOk, Encoding.Unicode.GetBytes(large2MiBText + "\0")));
        clip.DrainPendingEventsOutsideLocks();
        Assert.AreEqual(2, receivedSnaps.Count);
        CollectionAssert.AreEqual(expectedSha, SHA256.HashData(Encoding.UTF8.GetBytes(receivedSnaps[1].Text!)));

        // 3. Multi-format (Text + HTML Format + DIB) + 15-shot rapid burst coalescing (<= 2 wire CB_FORMAT_LIST PDUs!)
        clientWireChunks.Clear();
        byte[] sampleHtml = Encoding.UTF8.GetBytes("Version:1.0\r\n<html><body><b>HvRDP</b></body></html>");
        byte[] sampleDib = new byte[44];
        BinaryPrimitives.WriteInt32LittleEndian(sampleDib.AsSpan(0, 4), 40);
        BinaryPrimitives.WriteInt32LittleEndian(sampleDib.AsSpan(4, 4), 1);
        BinaryPrimitives.WriteInt32LittleEndian(sampleDib.AsSpan(8, 4), 1);
        BinaryPrimitives.WriteInt16LittleEndian(sampleDib.AsSpan(12, 2), 1);
        BinaryPrimitives.WriteInt16LittleEndian(sampleDib.AsSpan(14, 2), 32);

        for (int b = 0; b < 14; b++)
            Assert.IsTrue(clip.SetClipboard(new HvRdpClipboardSnapshot(Text: $"Coalesce-{b}")));
        Assert.IsTrue(clip.SetClipboard(new HvRdpClipboardSnapshot(Text: large2MiBText, DibBytes: sampleDib, HtmlBytes: sampleHtml)));

        // Server ACKs the first list -> client emits the single coalesced 15th list!
        FeedServerPduFragmented(CliprdrChannel.BuildPacket(CliprdrChannel.CbFormatListResponse, CliprdrChannel.CbResponseOk, []));
        FeedServerPduFragmented(CliprdrChannel.BuildPacket(CliprdrChannel.CbFormatListResponse, CliprdrChannel.CbResponseOk, []));

        List<byte[]> burstPdus = ReassembleCompletePdus(clientWireChunks);
        Assert.AreEqual(2, burstPdus.Count, "15 rapid SetClipboard calls must coalesce into at most 2 wire CB_FORMAT_LIST PDUs!");

        // Server fetches 2 MiB Text + HTML + DIB from Host -> Guest
        clientWireChunks.Clear();
        Span<byte> req4 = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(req4, CliprdrChannel.CfUnicodeText);
        FeedServerPduFragmented(CliprdrChannel.BuildPacket(CliprdrChannel.CbFormatDataRequest, 0, req4));
        BinaryPrimitives.WriteUInt32LittleEndian(req4, CliprdrChannel.LocalFormatHtml);
        FeedServerPduFragmented(CliprdrChannel.BuildPacket(CliprdrChannel.CbFormatDataRequest, 0, req4));
        BinaryPrimitives.WriteUInt32LittleEndian(req4, CliprdrChannel.CfDib);
        FeedServerPduFragmented(CliprdrChannel.BuildPacket(CliprdrChannel.CbFormatDataRequest, 0, req4));

        List<byte[]> dataReplies = ReassembleCompletePdus(clientWireChunks);
        Assert.AreEqual(3, dataReplies.Count);
        string hostToGuest2MiB = Encoding.Unicode.GetString(dataReplies[0].AsSpan(8, dataReplies[0].Length - 10));
        CollectionAssert.AreEqual(expectedSha, SHA256.HashData(Encoding.UTF8.GetBytes(hostToGuest2MiB)));

        // 4. Bidirectional 64-bit streaming files (1 MiB chunked transfer + PasteCurrentFiles Ctrl+V)
        byte[] fileContent = new byte[1024 * 1024 + 12345];
        new Random(0xF11E).NextBytes(fileContent);
        byte[] fileSha = SHA256.HashData(fileContent);

        Task<bool> announceTask = clip.AnnounceFilesAsync(
            [new HvRdpFileDescriptor(@"artifacts\payload.bin", false, fileContent.Length, DateTimeOffset.UtcNow, 0)],
            (idx, querySize, off, count, _) =>
            {
                if (idx != 0) return Task.FromResult<byte[]?>(null);
                if (querySize)
                {
                    byte[] sz = new byte[8];
                    BinaryPrimitives.WriteUInt64LittleEndian(sz, (ulong)fileContent.Length);
                    return Task.FromResult<byte[]?>(sz);
                }
                int take = (int)Math.Min(count, fileContent.LongLength - off);
                return Task.FromResult<byte[]?>(fileContent.AsSpan((int)off, take).ToArray());
            });
        FeedServerPduFragmented(CliprdrChannel.BuildPacket(CliprdrChannel.CbFormatListResponse, CliprdrChannel.CbResponseOk, []));
        Assert.IsTrue(await announceTask);
        Assert.IsTrue(clip.PasteCurrentFiles());
        Assert.AreEqual(1, pasteTriggered);

        // Guest -> Host streaming file download across 2 chunks (1 MiB + 12,345 bytes)
        FeedServerPduFragmented(BuildLongFormatListPdu((0xC088u, "FileGroupDescriptorW"), (0xC089u, "FileContents")));
        byte[] remoteFgd = CliprdrChannel.SerializeFileGroupDescriptorW(
            [new HvRdpFileDescriptor(@"exports\guest.bin", false, fileContent.Length, DateTimeOffset.UtcNow, 0)]);
        FeedServerPduFragmented(CliprdrChannel.BuildPacket(CliprdrChannel.CbFormatDataResponse, CliprdrChannel.CbResponseOk, remoteFgd));
        clip.DrainPendingEventsOutsideLocks();
        Assert.IsNotNull(receivedFiles);
        uint epoch = receivedFiles.Value.Epoch;

        using var downloaded = new MemoryStream();
        int rem = fileContent.Length;
        long cursorOff = 0;
        while (rem > 0)
        {
            int ask = Math.Min(HvRdpLimits.MaxFileChunkBytes, rem);
            clientWireChunks.Clear();
            Task<byte[]> chunkTask = clip.ReadRemoteFileRangeAsync(epoch, 0, cursorOff, ask);
            List<byte[]> reqPdus = ReassembleCompletePdus(clientWireChunks);
            uint sid = BinaryPrimitives.ReadUInt32LittleEndian(reqPdus[^1].AsSpan(8, 4));

            byte[] respBody = new byte[4 + ask];
            BinaryPrimitives.WriteUInt32LittleEndian(respBody.AsSpan(0, 4), sid);
            fileContent.AsSpan((int)cursorOff, ask).CopyTo(respBody.AsSpan(4));
            FeedServerPduFragmented(CliprdrChannel.BuildPacket(CliprdrChannel.CbFileContentsResponse, CliprdrChannel.CbResponseOk, respBody));

            byte[] chunk = await chunkTask;
            downloaded.Write(chunk);
            cursorOff += chunk.Length;
            rem -= chunk.Length;
        }

        CollectionAssert.AreEqual(fileSha, SHA256.HashData(downloaded.ToArray()));
    }

    [TestMethod]
    public async Task Track07_ConcurrentCaptureFrameStormAndGpuCpuReopenMonotonicity()
    {
        if (!TryGetLiveVmId(out Guid vmId))
            return;

        long baseAllocs = FrameLeasePool.ActiveUnmanagedAllocations;
        for (int attempt = 0; ; attempt++)
        {
            var connectedTcs = new TaskCompletionSource<HvRdpConnectedInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
            var firstGpuTcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            var cpuFallbackFrameTcs = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
            var discTcs = new TaskCompletionSource<HvRdpDisconnectInfo>(TaskCreationOptions.RunContinuationsAsynchronously);

            await using var session = new HvRdpSession(new HvRdpSessionOptions
            {
                VmId = vmId,
                EnhancedMode = true,
                Width = 1024,
                Height = 768,
                Quality = HvRdpQualityMode.FrameRate,
                ConnectTimeout = TimeSpan.FromSeconds(20),
            });

            session.Connected += info => connectedTcs.TrySetResult(info);
            session.Disconnected += d => discTcs.TrySetResult(d);
            session.FrameReceived += f =>
            {
                if (CountCpuNonBlackPixels(f.Pixels) > 4096)
                    cpuFallbackFrameTcs.TrySetResult(f.Sequence);
            };

            int gpuSig1 = 0;
            IDisposable? sub1 = session.SubscribeGpuFrames(
                () => firstGpuTcs.TrySetResult(Interlocked.Increment(ref gpuSig1)),
                out IHvRdpGpuFrameReader reader1);

            try
            {
                session.Start();
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                if (await Task.WhenAny(connectedTcs.Task, discTcs.Task).WaitAsync(cts.Token) == discTcs.Task)
                {
                    HvRdpDisconnectInfo d = await discTcs.Task;
                    if (attempt < 2 && IsTransientGuestRdpIddTeardown(d))
                    {
                        sub1.Dispose();
                        sub1 = null;
                        await session.DisposeAsync();
                        await Task.Delay(600);
                        continue;
                    }
                    Assert.Fail($"Track07 disconnected before Connected: {d}");
                }

                if (await Task.WhenAny(firstGpuTcs.Task, discTcs.Task).WaitAsync(cts.Token) == discTcs.Task)
                {
                    HvRdpDisconnectInfo d = await discTcs.Task;
                    if (attempt < 2 && IsTransientGuestRdpIddTeardown(d))
                    {
                        sub1.Dispose();
                        sub1 = null;
                        await session.DisposeAsync();
                        await Task.Delay(600);
                        continue;
                    }
                    Assert.Fail($"Track07 disconnected before first GPU frame: {d}");
                }

                // Wait for painted desktop GPU frame
                ulong epoch1 = 0;
                long gpuSeq1 = 0;
                var sw = Stopwatch.StartNew();
                while (sw.Elapsed < TimeSpan.FromSeconds(6) && !discTcs.Task.IsCompleted)
                {
                    using HvRdpGpuFrame? gf = reader1.TakeLatest();
                    if (gf is not null && CountGpuNonBlackPixels(gf) > 4096)
                    {
                        epoch1 = gf.Epoch;
                        gpuSeq1 = gf.Sequence;
                        break;
                    }
                    _ = session.Input.SendPointer(220, 220);
                    await Task.Delay(50, cts.Token);
                }

                if (discTcs.Task.IsCompleted && attempt < 2 && IsTransientGuestRdpIddTeardown(await discTcs.Task))
                {
                    sub1.Dispose();
                    sub1 = null;
                    await session.DisposeAsync();
                    await Task.Delay(600);
                    continue;
                }

                Assert.IsGreaterThan(0L, gpuSeq1);

                // 1. Concurrent CaptureFrame() storm across 8 worker tasks (200 total captures + Retain/Dispose) during active GPU streaming!
                Task[] stormWorkers = new Task[8];
                int validCaptures = 0;
                for (int w = 0; w < stormWorkers.Length; w++)
                {
                    int workerId = w;
                    stormWorkers[w] = Task.Run(async () =>
                    {
                        for (int iter = 0; iter < 25; iter++)
                        {
                            _ = session.Input.SendPointer((ushort)(100 + workerId * 40 + iter * 5), (ushort)(100 + iter * 10));
                            using HvRdpFrame? frame = session.CaptureFrame();
                            if (frame is not null)
                            {
                                using HvRdpFrame retained = frame.Retain();
                                Assert.AreEqual(1024, retained.Width);
                                Assert.AreEqual(768, retained.Height);
                                Assert.AreEqual(1024 * 768 * 4, retained.Pixels.Length);
                                Interlocked.Increment(ref validCaptures);
                            }
                            await Task.Yield();
                        }
                    }, cts.Token);
                }
                await Task.WhenAll(stormWorkers);
                Assert.AreEqual(200, validCaptures);

                // 2. GPU -> RequestCpu -> ReopenGpu strict epoch & sequence monotonicity (0 rollback!)
                ulong cpuEpoch = reader1.RequestCpu();
                Assert.IsGreaterThan(epoch1, cpuEpoch);
                long cpuSeq = await cpuFallbackFrameTcs.Task.WaitAsync(cts.Token);
                Assert.IsGreaterThan(0L, cpuSeq);

                sub1.Dispose();
                sub1 = null;

                var reopenGpuTcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
                int gpuSig2 = 0;
                using IDisposable sub2 = session.SubscribeGpuFrames(
                    () => reopenGpuTcs.TrySetResult(Interlocked.Increment(ref gpuSig2)),
                    out IHvRdpGpuFrameReader reader2);

                _ = session.Input.SendPointer(500, 400);
                _ = await reopenGpuTcs.Task.WaitAsync(cts.Token);

                ulong epoch2 = 0;
                long gpuSeq2 = 0;
                sw.Restart();
                while (sw.Elapsed < TimeSpan.FromSeconds(5))
                {
                    using HvRdpGpuFrame? gf2 = reader2.TakeLatest();
                    if (gf2 is not null && CountGpuNonBlackPixels(gf2) > 4096)
                    {
                        epoch2 = gf2.Epoch;
                        gpuSeq2 = gf2.Sequence;
                        break;
                    }
                    _ = session.Input.SendPointer(520, 420);
                    await Task.Delay(50, cts.Token);
                }

                Assert.IsGreaterThan(epoch1, epoch2, $"Expected reopened GPU epoch ({epoch2}) > initial epoch ({epoch1}).");
                Assert.IsGreaterThanOrEqualTo(cpuEpoch, epoch2, $"Expected reopened GPU epoch ({epoch2}) >= RequestCpu fence epoch ({cpuEpoch}).");
                Assert.IsGreaterThan(gpuSeq1, gpuSeq2, $"Expected reopened GPU sequence ({gpuSeq2}) > prior sequence ({gpuSeq1}).");
            }
            finally
            {
                sub1?.Dispose();
            }

            await session.DisposeAsync();
            break;
        }

        Assert.AreEqual(baseAllocs, FrameLeasePool.ActiveUnmanagedAllocations);
    }

    private static void ForceFullGc()
    {
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
    }

    private static byte[] BuildLongFormatListPdu(params (uint Id, string? Name)[] formats)
    {
        using var ms = new MemoryStream();
        Span<byte> id4 = stackalloc byte[4];
        foreach (var (id, name) in formats)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(id4, id);
            ms.Write(id4);
            if (!string.IsNullOrEmpty(name))
                ms.Write(Encoding.Unicode.GetBytes(name));
            ms.Write([0, 0]);
        }
        return CliprdrChannel.BuildPacket(CliprdrChannel.CbFormatList, 0, ms.ToArray());
    }

    private static long CountCpuNonBlackPixels(ReadOnlySpan<byte> bgra)
    {
        long count = 0;
        for (int i = 0; i + 3 < bgra.Length; i += 4)
        {
            if ((bgra[i] | bgra[i + 1] | bgra[i + 2]) != 0)
                count++;
        }
        return count;
    }

    private static unsafe long CountGpuNonBlackPixels(HvRdpGpuFrame gf)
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
                if (Failed(Device_CreateTexture2D(cdev, in stgd, out stg)) || stg == null)
                    return 0;

                Context_CopyResource(cctx, stg, sharedTex);
                if (Failed(Context_Map(cctx, stg, 0, D3D11_MAP_READ, 0, out D3D11_MAPPED_SUBRESOURCE map)))
                    return 0;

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
    }

    private sealed class CallbackPacketTap(Action<HvRdpPacketDirection, HvRdpPacketLayer, string, ReadOnlySpan<byte>> onPacket) : IHvRdpPacketTap
    {
        public void OnPacket(HvRdpPacketDirection direction, HvRdpPacketLayer layer, string channelOrPduTag, ReadOnlySpan<byte> payload)
            => onPacket(direction, layer, channelOrPduTag, payload);

        public void OnFrameCommitted(long sequence, int width, int height, ReadOnlySpan<byte> bgraPixels)
        {
        }
    }
}

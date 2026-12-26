using System.Diagnostics;
using HvRDP.Memory;

namespace HvRDP.Tests;

public sealed partial class LiveVmSessionTests
{
    [TestMethod]
    public async Task SessionModeSwitching_TransitionsBetweenBasicAndEnhancedModes()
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
}

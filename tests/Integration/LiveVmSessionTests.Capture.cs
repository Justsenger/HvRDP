using System.Diagnostics;
using HvRDP.Memory;

namespace HvRDP.Tests;

public sealed partial class LiveVmSessionTests
{
    [TestMethod]
    public async Task ConcurrentFrameCapture_PreservesSequenceMonotonicityAcrossGpuCpuTransitions()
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
                    Assert.Fail($"Capture session disconnected before Connected: {d}");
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
                    Assert.Fail($"Capture session disconnected before first GPU frame: {d}");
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

                // 1. Concurrent CaptureFrame storm across 8 worker tasks (200 total captures + Retain/Dispose) during active GPU streaming!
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
}

using HvRDP.Graphics;

namespace HvRDP.Tests.GpuMemory;

[TestClass, DoNotParallelize, TestCategory("HardwareGpu")]
public sealed class TextureConcurrencyTests : TrackResources
{
    [TestMethod]
    public Task DisposeWhileReplacementIsAllocatedMustRejectItsCommit() =>
        Task.Run(RaceReplacement).WaitAsync(TimeSpan.FromSeconds(8));

    private static async Task RaceReplacement()
    {
        using var rig = new TextureRig();
        var pool = rig.Pool;
        int current = SharedTexturePool.LiveSlots;
        var commitLock = Inspect.Read<object>(pool, "_poolLock");
        unsafe bool Replace() => pool.Resize(rig.Backend.Device, 32, 24);
        Task<bool> allocating;
        bool ready;
        // Pause the swap only. Resize builds its new set outside the lock.
        lock (commitLock)
        {
            allocating = Task.Run(Replace);
            ready = SpinWait.SpinUntil(() => Volatile.Read(ref SharedTexturePool.LiveSlots) == current + 4,
                TimeSpan.FromSeconds(3));
            pool.Dispose();
        }
        bool accepted = await allocating.WaitAsync(TimeSpan.FromSeconds(8));
        try
        {
            Assert.IsTrue(ready, "Did not reach replacement allocation.");
            rig.AssertRetired(accepted);
        }
        finally
        {
            pool.ResetDevice(0);
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task EightThreadsPublishConsumeAndRetireAcrossGenerations(bool returnKeys)
    {
        // Two producers and two readers share the pool with one worker each
        // for fallback, replacement, device reset, and close/disposal.
        for (int round = 0; round < 3; round++)
            await Task.Run(() => RunRound(returnKeys)).WaitAsync(TimeSpan.FromSeconds(8));
    }

    private static async Task RunRound(bool returnKeys)
    {
        using var rig = new TextureRig();
        var pool = rig.Pool;
        bool closed = false;
        int taken = 0, published = 0;
        var checkpoints = Enumerable.Range(0, 8).Select(_ => new Checkpoint()).ToArray();
        var seeded = Enumerable.Range(0, 6).Select(_ =>
            new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();
        var consumed = Enumerable.Range(0, 6).Select(_ =>
            new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();
        var seen = new System.Collections.Concurrent.ConcurrentDictionary<long, int>();
        void Exercise(int worker)
        {
            long previous = 0;
            for (int i = 0; i < 256; i++)
            {
                int phase = i / 32;
                if (i % 32 == 0)
                {
                    checkpoints[phase].Meet();
                    if (phase < 6)
                    {
                        if (worker == 0)
                        {
                            rig.Resize();
                            Assert.IsTrue(rig.Publish((ulong)i * 11));
                            Interlocked.Increment(ref published);
                            seeded[phase].SetResult();
                        }
                        if (worker is 2 or 3)
                            seeded[phase].Task.WaitAsync(TimeSpan.FromSeconds(8)).GetAwaiter().GetResult();
                        else
                            consumed[phase].Task.WaitAsync(TimeSpan.FromSeconds(8)).GetAwaiter().GetResult();
                    }
                }
                if (worker is 2 or 3)
                {
                    using var frame = pool.TakeLatest();
                    if (frame is null) { Thread.Yield(); continue; }
                    using var witness = new HandleWitness(frame.TextureHandle.DangerousGetHandle());
                    if (returnKeys)
                    {
                        using var read = rig.Open(frame);
                    }
                    Assert.IsTrue(seen.TryAdd(frame.Sequence, worker));
                    Assert.IsGreaterThan(previous, frame.Sequence);
                    previous = frame.Sequence;
                    frame.Dispose();
                    witness.AssertClosed();
                    Interlocked.Increment(ref taken);
                    if (phase < 6) consumed[phase].TrySetResult();
                    continue;
                }
                Action[]? callbacks = null;
                lock (rig.Gate)
                {
                    if (closed)
                    {
                        Assert.IsFalse(rig.Publish((ulong)i));
                        Assert.IsNull(pool.TakeLatest());
                        pool.Dispose();
                        continue;
                    }
                    switch (worker)
                    {
                        case 0 or 1:
                            pool.GetDeliveryMode(32, 24, out bool gpu, out bool resize);
                            if (gpu && !resize && rig.Publish((ulong)i * 11, out callbacks))
                                Interlocked.Increment(ref published);
                            break;
                        case 4:
                            pool.RequestCpuFallback();
                            Assert.IsNull(pool.TakeLatest());
                            pool.CloseSubscriber(rig.Subscriber);
                            pool.OpenSubscriber(rig.Subscriber);
                            break;
                        case 5 when i % 16 == 0:
                            rig.Resize();
                            break;
                        case 6 when i % 32 == 0:
                            pool.ResetDevice(rig.Backend.AdapterLuid);
                            Assert.IsTrue(rig.NeedsResize());
                            rig.Resize();
                            break;
                        case 7:
                            Assert.IsTrue(pool.CloseSubscriber(rig.Subscriber));
                            if (i == 192)
                            {
                                pool.Dispose();
                                closed = true;
                            }
                            else pool.OpenSubscriber(rig.Subscriber);
                            break;
                    }
                }
                if (callbacks != null) foreach (var callback in callbacks) callback();
                Thread.Yield();
            }
        }

        var workers = Enumerable.Range(0, 8).Select(i => Task.Factory.StartNew(() => Exercise(i),
            CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)).ToArray();
        await Task.WhenAll(workers).WaitAsync(TimeSpan.FromSeconds(8));
        Assert.IsTrue(closed);
        Assert.IsGreaterThanOrEqualTo(6, taken);
        Assert.IsGreaterThanOrEqualTo(6, published);
        Assert.AreEqual((long)published, pool.CurrentSequence);
        Assert.IsFalse(pool.IsReadyForTake);
        Assert.IsNull(pool.TakeLatest());
    }

    private sealed class Checkpoint
    {
        private readonly TaskCompletionSource _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _count;

        internal void Meet()
        {
            if (Interlocked.Increment(ref _count) == 8) _gate.SetResult();
            _gate.Task.WaitAsync(TimeSpan.FromSeconds(8)).GetAwaiter().GetResult();
        }
    }
}

using HvRDP.Graphics;
using HvRDP.Memory;
using HvRDP.Transport;

namespace HvRDP.Tests;

[TestClass, DoNotParallelize]
public sealed class WorkerQueueTests
{
    [TestMethod]
    public async Task GraphicsWorkerSerializesConcurrentProducersAndDrainsBeforeExit()
    {
        var worker = new GraphicsReceiveThread();
        var seen = new List<(int Producer, int Index, int Thread, ApartmentState Apartment)>();
        try
        {
            var producers = Enumerable.Range(0, 4).Select(id => Task.Run(() =>
            {
                for (int i = 0; i < 64; i++)
                {
                    int item = i;
                    worker.UnsafeOnCompleted(() => seen.Add((id, item,
                        Environment.CurrentManagedThreadId, Thread.CurrentThread.GetApartmentState())));
                }
            }));
            await Task.WhenAll(producers).WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            await worker.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        }
        Assert.AreEqual(256, seen.Count);
        Assert.AreEqual(1, seen.Select(item => item.Thread).Distinct().Count());
        Assert.IsTrue(seen.All(item => item.Apartment == ApartmentState.MTA));
        for (int id = 0; id < 4; id++)
            CollectionAssert.AreEqual(Enumerable.Range(0, 64).ToArray(),
                seen.Where(item => item.Producer == id).Select(item => item.Index).ToArray());
        Assert.ThrowsExactly<ObjectDisposedException>(() => worker.OnCompleted(static () => { }));
    }

    [TestMethod]
    public async Task TransportCloseDrainsEveryAcceptedActionExactlyOnceIncludingSelfDispose()
    {
        using var worker = new TransportIoWorker("HvRDP FIFO test");
        using var release = new ManualResetEvent(false);
        var seen = new List<int>();
        Assert.IsTrue(worker.Post(() =>
        {
            release.WaitOne(TimeSpan.FromSeconds(5));
            worker.Dispose();
        }));
        for (int i = 0; i < 128; i++)
        {
            int item = i;
            Assert.IsTrue(worker.Post(() => seen.Add(item)));
        }
        release.Set();
        await Task.Run(worker.Dispose).WaitAsync(TimeSpan.FromSeconds(10));
        CollectionAssert.AreEqual(Enumerable.Range(0, 128).ToArray(), seen);
        Assert.IsFalse(worker.Post(static () => { }));
        await Assert.ThrowsExactlyAsync<ObjectDisposedException>(() => worker.RunAsync(() => 1));
    }

    [TestMethod]
    public async Task ClosingFullQueueReleasesProducerAndPreservesAcceptedWork()
    {
        var queue = new WorkerQueue(1);
        int calls = 0;
        queue.Add(() => calls++);
        var producer = Task.Run(() => queue.TryAdd(() => calls++));
        queue.Complete();
        Assert.IsFalse(await producer.WaitAsync(TimeSpan.FromSeconds(5)));
        queue.Drain();
        Assert.AreEqual(1, calls);
    }

    [TestMethod]
    public void SlotReleaseOnlyWakesAfterPressureAndCannotLoseExclusiveFront()
    {
        int wakes = 0;
        var pool = new FrameLeasePool(() => wakes++);
        var slots = Enumerable.Range(0, 4).Select(_ => pool.TryTakeSlot()!).ToArray();
        try
        {
            var front = slots[0];
            Assert.IsTrue(front.TryRetain());
            front.Release();
            Assert.AreEqual(0, wakes);
            Assert.IsNull(pool.TryTakeSlot(front));
            Assert.AreEqual(1, wakes);
            Assert.IsTrue(front.TryRetain());
            Assert.IsNull(pool.TryTakeSlot(front));
            front.Release();
            Assert.AreEqual(2, wakes);
        }
        finally
        {
            pool.Close();
            foreach (var slot in slots) slot.Release();
        }
    }
}

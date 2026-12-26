using HvRDP.Memory;

namespace HvRDP.Tests.DisplayAndInput;

[TestClass]
public sealed class ReaderRaceTests
{
    [TestMethod]
    [DataRow("cancel")]
    [DataRow("enqueue")]
    [DataRow("race")]
    public async Task CancelVsWriterCannotPoisonNextGeneration(string order)
    {
        await RaceAsync().WaitAsync(TimeSpan.FromSeconds(5));

        async Task RaceAsync()
        {
            using var q = new OutboundQueue();
            for (int i = 0; i < 512; i++)
            {
                using var stop = new CancellationTokenSource();
                var wait = q.WaitToReadAsync(stop.Token).AsTask();
                var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                ushort code = (ushort)(1 + i % 255);
                async Task Write()
                {
                    await start.Task;
                    Assert.IsTrue(q.TryEnqueueScanCode(code, false, true));
                }
                async Task Cancel()
                {
                    await start.Task;
                    stop.Cancel();
                }
                if (order == "cancel") stop.Cancel();
                var producer = Write();
                var cancellation = order == "enqueue" ? Task.CompletedTask : Cancel();
                start.SetResult();
                try
                {
                    Assert.IsTrue(await wait);
                    Assert.AreNotEqual("cancel", order);
                }
                catch (OperationCanceledException error)
                {
                    Assert.AreEqual(stop.Token, error.CancellationToken);
                    Assert.AreNotEqual("enqueue", order);
                }
                await producer;
                Assert.AreEqual(code, Offline.Read(q).Code);
                Assert.AreEqual(0, q.PendingWakeups);
                var following = q.WaitToReadAsync(default).AsTask();
                await cancellation;
                stop.Cancel();
                Assert.IsFalse(following.IsCompleted);
                Assert.IsTrue(q.TryEnqueueScanCode(code, false, false));
                Assert.IsTrue(await following);
                var up = Offline.Read(q);
                Assert.AreEqual(code, up.Code);
                Assert.IsFalse(up.Down);
            }
        }
    }

    [TestMethod]
    public async Task ReaderLeaseSpansCompletionAndVersionWrap()
    {
        await Task.Run(async () =>
        {
            using var q = new OutboundQueue();
            using var stop = new CancellationTokenSource();
            for (int i = 0; i < 65538; i++)
            {
                var pending = q.WaitToReadAsync(stop.Token);
                Assert.IsFalse(pending.IsCompleted);
                Assert.IsTrue(q.TryEnqueueScanCode(30, false, (i & 1) == 0));
                Assert.AreEqual(1, q.PendingWakeups);
                if (i is 0 or 65535 or 65536)
                    Assert.ThrowsExactly<InvalidOperationException>(() => { _ = q.WaitToReadAsync(default); });
                Assert.IsTrue(await pending);
                Assert.AreEqual(0, q.PendingWakeups);
                Assert.AreEqual((i & 1) == 0, Offline.Read(q).Down);
            }
        }).WaitAsync(TimeSpan.FromSeconds(5));
    }

    [TestMethod]
    [DataRow("close")]
    [DataRow("cancel")]
    [DataRow("both")]
    public async Task CloseAndCancellationSettleOneReaderExactlyOnce(string first)
    {
        await RaceAsync().WaitAsync(TimeSpan.FromSeconds(5));

        async Task RaceAsync()
        {
            for (int i = 0; i < 128; i++)
            {
                using var stop = new CancellationTokenSource();
                using var q = new OutboundQueue();
                var read = q.WaitToReadAsync(stop.Token).AsTask();
                if (first == "cancel") stop.Cancel();
                if (first == "close") q.Close();
                await Task.WhenAll(Task.Run(q.Close), Task.Run(stop.Cancel));
                try
                {
                    Assert.IsFalse(await read);
                    Assert.AreNotEqual("cancel", first);
                }
                catch (OperationCanceledException error)
                {
                    Assert.AreEqual(stop.Token, error.CancellationToken);
                    Assert.AreNotEqual("close", first);
                }
                Assert.AreEqual(0, q.PendingWakeups);
                Assert.IsFalse(await q.WaitToReadAsync(default));
                Assert.IsFalse(q.TryEnqueueScanCode(30, false, true));
                Assert.IsFalse(q.TryEnqueueScanCodes([new(30, false, true)]));
            }
        }
    }

    [TestMethod]
    [DataRow(2, 64)]
    [DataRow(4, 32)]
    [DataRow(16, 8)]
    public async Task ProducersCannotSplitAtomicKeyPairs(int producers, int pairs)
    {
        using var q = new OutboundQueue();
        var waiting = q.WaitToReadAsync(default).AsTask();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var workers = Enumerable.Range(1, producers).Select(async id =>
        {
            await release.Task;
            for (int i = 0; i < pairs; ++i)
            {
                ushort key = (ushort)((id - 1) * pairs + i + 1);
                Assert.IsTrue(q.TryEnqueueScanCodes([new(key, true, true), new(key, true, false)]));
            }
        }).ToArray();
        release.SetResult();
        await Task.WhenAll(workers).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsTrue(await waiting.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.AreEqual(256, q.Count);
        int[] next = new int[producers];
        while (q.Count > 0)
        {
            var down = Offline.Read(q);
            var up = Offline.Read(q);
            Assert.IsTrue(down.Down);
            Assert.IsFalse(up.Down);
            Assert.AreEqual(OutboundCommandKind.ScanCode, down.Kind);
            Assert.AreEqual(down.Kind, up.Kind);
            Assert.AreEqual((down.Code, down.Extended), (up.Code, up.Extended));
            int producer = (down.Code - 1) / pairs;
            Assert.AreEqual(producer * pairs + ++next[producer], (int)down.Code);
        }
        Assert.IsTrue(next.All(n => n == pairs));
    }
}

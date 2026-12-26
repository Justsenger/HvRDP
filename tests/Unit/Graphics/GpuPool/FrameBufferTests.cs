using HvRDP.Channels;
using static HvRDP.Tests.GpuMemory.Inspect;
using static HvRDP.Tests.GpuMemory.LocalMapping;

namespace HvRDP.Tests.GpuMemory;

[TestClass, DoNotParallelize]
public sealed class FrameBufferTests : TrackResources
{
    [TestMethod]
    [DataRow(-1, 0, 2, 2)]
    [DataRow(0, -1, 2, 2)]
    [DataRow(3, 0, 5, 3)]
    [DataRow(0, 2, 4, 4)]
    [DataRow(int.MinValue, 0, int.MaxValue, 1)]
    [DataRow(0, int.MinValue, 1, int.MaxValue)]
    [DataRow(4, 0, 5, 1)]
    [DataRow(0, 3, 1, 4)]
    public Task OutOfRangeDamageNeitherPublishesNorAcknowledges(int l, int t, int r, int b) =>
        Task.Run(() =>
        {
            using var map = new LocalMapping();
            var damage = new HvRdpRect(l, t, r, b);
            map.Dirty(damage);
            Assert.AreEqual((FbrBasicChannel.ErrorInvalidData, false), map.Capture(true));
            Assert.AreEqual(damage, map.Rectangle);
            Assert.IsNull(map.Cpu.CaptureLatestFrame());
            map.Dirty(new(0, 0, 1, 1));
            Assert.AreEqual((0u, true), map.Capture(true));
            using var valid = map.Cpu.ProduceNextFrame();
            Assert.IsNotNull(valid);
            Pixel(valid, 3, 2, 12);
        }).WaitAsync(TimeSpan.FromSeconds(8));

    [TestMethod]
    [DataRow(3, 0, 1, 2)]
    [DataRow(0, 2, 3, 1)]
    [DataRow(0, 0, 0, 3)]
    [DataRow(0, 1, 4, 1)]
    [DataRow(0, 0, 0, 0)]
    public Task EmptyOrInvertedIncrementDoesNotReplaceTheFront(int l, int t, int r, int b) =>
        Task.Run(() =>
        {
            using var map = new LocalMapping();
            Assert.AreEqual((0u, true), map.Capture(true));
            using var front = map.Cpu.ProduceNextFrame();
            Assert.IsNotNull(front);
            map.Pattern(60);
            var damage = new HvRdpRect(l, t, r, b);
            map.Dirty(damage);
            var result = map.Capture();
            Assert.IsFalse(result.Copied);
            Assert.AreEqual(damage, map.Rectangle);
            Assert.IsNull(map.Cpu.ProduceNextFrame());
            using var same = map.Cpu.CaptureLatestFrame();
            Assert.IsNotNull(same);
            Assert.AreEqual(front.Sequence, same.Sequence);
            Pixel(same, 0, 0, 1);
        }).WaitAsync(TimeSpan.FromSeconds(8));

    [TestMethod]
    [DataRow(false, 0, 0, 1, 1)]
    [DataRow(true, 3, 2, 4, 3)]
    [DataRow(false, 3, 0, 4, 3)]
    [DataRow(true, 0, 1, 4, 2)]
    [DataRow(true, 0, 0, 4, 3)]
    [DataRow(false, 1, 1, 3, 3)]
    public Task DirtyCopyPreservesNeighboursAndOnlyClearsTheRectangle(bool bottomUp, int l, int t, int r, int b) =>
        Task.Run(() =>
        {
            using var map = new LocalMapping();
            map.Header(4, bottomUp ? 3 : -3);
            Assert.AreEqual((0u, true), map.Capture(true, bottomUp));
            using var old = map.Cpu.ProduceNextFrame();
            Assert.IsNotNull(old);
            map.Pattern(90);
            map.Dirty(new(l, t, r, b));
            Assert.AreEqual((0u, true), map.Capture(false, bottomUp));
            Assert.AreEqual(default(HvRdpRect), map.Rectangle);
            using var frame = map.Cpu.ProduceNextFrame();
            Assert.IsNotNull(frame);
            Assert.AreEqual(new HvRdpRect(l, t, r, b), frame.DamageBounds);
            for (int y = 0; y < 3; y++)
            for (int x = 0; x < 4; x++)
            {
                int offset = (bottomUp ? 2 - y : y) * 4 + x;
                Pixel(old, x, y, 1 + offset);
                Pixel(frame, x, y, (x >= l && x < r && y >= t && y < b ? 90 : 1) + offset);
            }
            Assert.AreEqual((0u, false), map.Capture(false, bottomUp));
        }).WaitAsync(TimeSpan.FromSeconds(8));

    [TestMethod]
    [DataRow(16, 39)]
    [DataRow(20, 5)]
    [DataRow(24, 3)]
    [DataRow(28, (32 << 16) | 2)]
    [DataRow(28, (24 << 16) | 1)]
    [DataRow(32, 1)]
    public Task ChangedBitmapHeaderAbortsAnIncrementalReservation(int offset, int value) =>
        Task.Run(() =>
        {
            using var map = new LocalMapping();
            Assert.AreEqual((0u, true), map.Capture(true));
            using var first = map.Cpu.ProduceNextFrame();
            Assert.IsNotNull(first);
            map.Dirty(new(1, 1, 2, 2));
            map.Write(offset, value);
            Assert.AreEqual((FbrBasicChannel.ErrorInvalidData, false), map.Capture());
            Assert.IsNull(map.Cpu.ProduceNextFrame());
            map.Header(4, -3);
            Assert.AreEqual((0u, true), map.Capture());
        }).WaitAsync(TimeSpan.FromSeconds(8));

    [TestMethod]
    [DataRow(0, 1)]
    [DataRow(1, 0)]
    [DataRow(int.MaxValue, 2)]
    [DataRow(1 << 30, 1)]
    [DataRow(65536, 65536)]
    [DataRow(8192, 2048)]
    [DataRow(4, int.MinValue)]
    [DataRow(4, 8193)]
    [DataRow(-1, 3)]
    public Task SetupRejectsInvalidDimensionsBeforePixelView(int width, int height) =>
        Task.Run(() =>
        {
            using var map = new LocalMapping();
            map.Header(width, height);
            var error = Assert.ThrowsExactly<HvRdpProtocolException>(map.Open);
            Assert.AreEqual(HvRdpErrorCode.FbrSharedMemoryFailed, error.ErrorCode);
            StringAssert.Contains(error.Message, "Invalid FBR BITMAPINFOHEADER");
            map.AssertReleased();
            Assert.AreEqual(0, map.Notifications);
            Assert.IsNull(map.Cpu.CaptureLatestFrame());
        }).WaitAsync(TimeSpan.FromSeconds(8));

    [TestMethod]
    [DataRow(0, 1, 1)]
    [DataRow(4096, 1025, 1)]
    [DataRow(4096, 32, -33)]
    [DataRow(8192, 64, 33)]
    public Task PixelViewMustFitActualPageBackedLength(int bytes, int width, int height) =>
        Task.Run(() =>
        {
            using var map = new LocalMapping(bytes);
            map.Header(width, height);
            map.Dirty(default);
            var error = Assert.ThrowsExactly<HvRdpProtocolException>(map.Open);
            StringAssert.Contains(error.Message, "MapViewOfFile(pixels)");
            map.AssertReleased();
            Assert.AreEqual(0, map.Notifications);
            Assert.IsEmpty(map.Replies);
            Assert.IsNull(map.Cpu.ProduceNextFrame());
        }).WaitAsync(TimeSpan.FromSeconds(8));

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public Task StopEventWinsEvenWithAvailableMutex(bool sessionStop) =>
        Task.Run(() =>
        {
            using var map = new LocalMapping();
            map.Stop(sessionStop);
            Assert.AreEqual((FbrBasicChannel.ErrorCancelled, false), map.Capture(true));
            Assert.AreEqual(new HvRdpRect(0, 0, 4, 3), map.Rectangle);
            Assert.IsNull(map.Cpu.CaptureLatestFrame());
        }).WaitAsync(TimeSpan.FromSeconds(8));

    [TestMethod]
    public async Task CloseDuringInitialNotificationCannotInstallALateWaiter()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var map = new LocalMapping(onFirst: () =>
        {
            entered.SetResult();
            resume.Task.WaitAsync(TimeSpan.FromSeconds(8)).GetAwaiter().GetResult();
        });
        var opening = Task.Run(map.Open);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(8));
            var header = PointerValue(map.Channel, "_mappedHeader");
            var pixels = PointerValue(map.Channel, "_mappedPixels");
            AssertMapping(header, true);
            AssertMapping(pixels, true);
            await Task.Run(map.Channel.OnClose).WaitAsync(TimeSpan.FromSeconds(8));
            AssertMapping(header, false);
            AssertMapping(pixels, false);
            map.AssertReleased();
        }
        finally
        {
            resume.TrySetResult();
            await opening.WaitAsync(TimeSpan.FromSeconds(8));
        }
        Assert.IsEmpty(map.Replies);
        Assert.IsNull(Read<Thread?>(map.Channel, "_waitThread"),
            "The closed mapping acquired a waiter after OnClose returned.");
    }

    [TestMethod]
    public async Task ConcurrentCloseCallsDrainTheSameWaiter()
    {
        // Close once on the event thread while another closer is already
        // joining that thread. The two teardown paths never race native frees.
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        FbrBasicChannel? callbackOwner = null;
        using var map = new LocalMapping(onSecond: () =>
        {
            entered.TrySetResult();
            release.Task.WaitAsync(TimeSpan.FromSeconds(8)).GetAwaiter().GetResult();
            callbackOwner!.OnClose();
        });
        var channel = callbackOwner = map.Channel;
        await Task.Run(map.Open).WaitAsync(TimeSpan.FromSeconds(8));
        var worker = Read<Thread>(channel, "_waitThread");
        var header = PointerValue(channel, "_mappedHeader");
        var pixels = PointerValue(channel, "_mappedPixels");
        map.Dirty(new(0, 1, 2, 3));
        map.Update.Set();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(8));
        var stop = Read<EventWaitHandle>(channel, "_channelStop");
        var closing = Task.Run(channel.OnClose);
        try
        {
            Assert.IsTrue(await Task.Run(() => stop.WaitOne(3000)).WaitAsync(TimeSpan.FromSeconds(8)));
        }
        finally
        {
            release.TrySetResult();
            await closing.WaitAsync(TimeSpan.FromSeconds(8));
        }
        Assert.IsFalse(worker.IsAlive);
        AssertMapping(header, false);
        AssertMapping(pixels, false);
        map.AssertReleased();
        Assert.IsTrue(await map.Incremental.Task.WaitAsync(TimeSpan.FromSeconds(8)));
        Assert.IsNull(map.Fatal, map.Fatal?.Message);
    }

    [TestMethod]
    [DataRow("idle")]
    [DataRow("updated")]
    [DataRow("mutex")]
    [DataRow("sessionStop")]
    public Task CloseJoinsEventLoopAndUnmapsBothViews(string state) =>
        Task.Run(() =>
        {
            using var map = new LocalMapping();
            map.Header(32, -32); // Exactly one page.
            map.Open();
            Assert.AreEqual(1, map.Notifications);
            Assert.AreEqual(1, map.Replies.Count);
            using var first = map.Cpu.ProduceNextFrame();
            Assert.IsNotNull(first);
            Pixel(first, 0, 0, 1);
            var worker = Read<Thread>(map.Channel, "_waitThread");
            var header = PointerValue(map.Channel, "_mappedHeader");
            var pixels = PointerValue(map.Channel, "_mappedPixels");
            AssertMapping(header, true);
            AssertMapping(pixels, true);
            using var section = new HandleWitness(Read<nint>(map.Channel, "_vmmsMapping"));
            using var mutex = new HandleWitness(Read<nint>(map.Channel, "_vmmsMutex"));
            using var update = new HandleWitness(Read<nint>(map.Channel, "_vmmsEvent"));
            if (state == "sessionStop") map.Stop(true);
            if (state == "updated")
            {
                map.Pattern(111);
                map.Dirty(new(0, 0, 1, 1));
                map.Update.Set();
                Assert.IsTrue(map.Incremental.Task.WaitAsync(TimeSpan.FromSeconds(8)).GetAwaiter().GetResult());
                using var changed = map.Cpu.ProduceNextFrame();
                Assert.IsNotNull(changed);
                Pixel(changed, 0, 0, 111);
                Pixel(changed, 1, 0, 2);
            }
            bool blocked = state == "mutex";
            if (blocked) Assert.IsTrue(map.Lock.WaitOne(0));
            try
            {
                if (blocked)
                {
                    map.Update.Set();
                    object capture = Read<object>(map.Cpu, "_captureGate");
                    Assert.IsTrue(SpinWait.SpinUntil(() =>
                    {
                        if (!Monitor.TryEnter(capture)) return true;
                        Monitor.Exit(capture);
                        return false;
                    }, TimeSpan.FromSeconds(2)));
                }
                map.Channel.OnClose();
            }
            finally
            {
                if (blocked) map.Lock.ReleaseMutex();
            }
            Assert.IsFalse(worker.IsAlive);
            AssertMapping(header, false);
            AssertMapping(pixels, false);
            section.AssertClosed();
            mutex.AssertClosed();
            update.AssertClosed();
            map.AssertReleased();
            map.Channel.OnClose();
            Assert.AreEqual(state == "updated" ? 2 : 1, map.Notifications);
        }).WaitAsync(TimeSpan.FromSeconds(8));
}

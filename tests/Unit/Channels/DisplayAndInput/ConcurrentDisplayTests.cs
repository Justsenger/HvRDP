using HvRDP.Channels;
using HvRDP.Memory;

namespace HvRDP.Tests.DisplayAndInput;

[TestClass]
public sealed class ConcurrentDisplayTests
{
    // Suspend the receive thread after the layout has been encoded but before it reaches the ring.
    // The dispatcher is free to run a full throttle period later.
    private sealed class DelayFirstWrite : IHvRdpPacketTap
    {
        internal readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _calls;

        public void OnPacket(HvRdpPacketDirection direction, HvRdpPacketLayer layer, string tag, ReadOnlySpan<byte> payload)
        {
            if (direction != HvRdpPacketDirection.Outbound || layer != HvRdpPacketLayer.McsChannel) return;
            if (Interlocked.Increment(ref _calls) != 1) return;
            Entered.SetResult();
            Resume.Task.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
        }

        public void OnFrameCommitted(long sequence, int width, int height, ReadOnlySpan<byte> pixels) { }
    }

    [TestMethod]
    [DataRow(1600, 900, 150u)]
    [DataRow(1280, 720, 200u)]
    public async Task CapsSenderCannotOvertakeNewerDispatcherWrite(int width, int height, uint scale)
    {
        var tap = new DelayFirstWrite();
        await using var runtime = new SessionRuntime(Offline.Options with { PacketTap = tap });
        runtime.OnConnectedInternal(new(true, true, true, 0));
        var run = runtime.Run;
        run.Channels.BindServerChannelIds([1004]);
        var d = Offline.Display(runtime);
        d.AcceptChannel(7, data => run.Dynamic.SendDynamicData(7, data));
        d.OnOpen();
        Assert.IsTrue(runtime.Input.RequestResize(1280, 720, 100));
        var receiving = Task.Run(() => d.OnDataReceived(DisplayProbe.Caps()));
        try
        {
            await tap.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.AreEqual(0, run.Outbound.Count);
            Assert.IsTrue(runtime.Input.RequestResize(width, height, scale));
            ulong dispatch = DisplayProbe.LastTick(d) + 200;
            d.GetWaitTimeoutMs(dispatch);
        }
        finally
        {
            tap.Resume.TrySetResult();
            await receiving.WaitAsync(TimeSpan.FromSeconds(5));
        }
        d.GetWaitTimeoutMs(DisplayProbe.LastTick(d) + 1000);
        var order = new List<Layout>();
        while (run.Outbound.TryDequeue(out var item))
        {
            Assert.AreEqual(OutboundItem.Operation.RawChannelWrite, item.Kind);
            Assert.AreEqual((ushort)1004, item.ChannelId);
            Assert.IsNotNull(item.Payload);
            order.Add(Layout.Decode(item.Payload.AsSpan()[^56..]));
        }
        Assert.AreEqual((width, height, scale), d.GetDesktopState().Target);
        Assert.IsNotEmpty(order);
        Assert.AreEqual(new Layout(width, height, scale), order[^1], string.Join(" -> ", order));
    }
}

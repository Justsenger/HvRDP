using Microsoft.VisualStudio.TestTools.UnitTesting;
using HvRDP.Channels;
using HvRDP.Graphics.D3D11;

namespace HvRDP.UnitTests;

public sealed partial class ReviewFixesAndAutoDetectTests
{
    [TestMethod]
    public async Task DispatcherRequestsRunOnOneReceiverAndIsolateFaults()
    {
        // Only exercise the managed dispatch queue. No device or transport.
        await using var receiver = new GraphicsReceiveThread();
        var owner = await receiver.InvokeAsync(() => Thread.CurrentThread).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsFalse(owner.IsThreadPoolThread);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            receiver.InvokeAsync<int>(() => throw new InvalidOperationException()));
        async Task Producer()
        {
            for (int i = 0; i < 100; i++)
            {
                var thread = await receiver.InvokeAsync(() => Thread.CurrentThread);
                Assert.AreSame(owner, thread);
            }
        }
        await Task.WhenAll(Task.Run(Producer), Task.Run(Producer)).WaitAsync(TimeSpan.FromSeconds(10));
        var inline = await receiver.InvokeAsync(() => receiver.InvokeAsync(() => Thread.CurrentThread).Result)
            .WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreSame(owner, inline);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task DisplayOnlyTrafficDoesNotAllocateGraphicsResources(bool requestGraphics)
    {
        await using var session = new HvRdpSession(new()
        {
            VmId = Guid.NewGuid(), EnhancedMode = true, Width = 1280, Height = 800
        });
        using var input = new AsyncPipeStream();
        using var output = new MemoryStream();
        var run = session.RunSteadyStateForTestingAsync(input, output, 1007, 1003, 1008, 0x000103EAu, new ushort[] { 1004 });
        input.Enqueue(BuildDrdynvcCreateRequestTpkt(1007, 1004, 1, "Microsoft::Windows::RDS::DisplayControl"));
        if (requestGraphics)
            input.Enqueue(BuildDrdynvcCreateRequestTpkt(1007, 1004, 2, RdpgfxChannel.DvcChannelName));
        input.Enqueue(BuildMcsDisconnectProviderUltimatumTpkt(reason: 1));
        input.Complete();

        var result = await run.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.AreEqual(HvRdpErrorCode.None, result.ErrorCode);
        Assert.AreEqual(requestGraphics, session.CurrentGraphics is not null);
    }

    private sealed class GraphicsThreadTap : IHvRdpPacketTap
    {
        internal readonly List<(Thread Thread, bool Pool, string? Name)> Receivers = new();

        public void OnPacket(HvRdpPacketDirection direction, HvRdpPacketLayer layer, string channelOrTag, ReadOnlySpan<byte> payload)
        {
            if (direction == HvRdpPacketDirection.Inbound && layer == HvRdpPacketLayer.McsChannel && channelOrTag == "drdynvc")
                Receivers.Add((Thread.CurrentThread, Thread.CurrentThread.IsThreadPoolThread, Thread.CurrentThread.Name));
        }

        public void OnFrameCommitted(long sequence, int width, int height, ReadOnlySpan<byte> bgraPixels) { }
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task ReceiveThreadExitsAfterCancellationOrFault(bool cancel)
    {
        Thread? receiver = null;
        async Task RunAsync()
        {
            await using var worker = new GraphicsReceiveThread();
            await worker;
            receiver = Thread.CurrentThread;
            Assert.IsFalse(receiver.IsThreadPoolThread);
            Assert.IsNull(SynchronizationContext.Current);
            await Task.Yield();
            Assert.AreNotSame(receiver, Thread.CurrentThread);
            await worker;
            Assert.AreSame(receiver, Thread.CurrentThread);
            Assert.IsTrue(worker.IsCompleted);
            if (cancel) throw new OperationCanceledException();
            throw new InvalidDataException();
        }

        var execution = RunAsync().WaitAsync(TimeSpan.FromSeconds(10));
        if (cancel) await Assert.ThrowsAsync<OperationCanceledException>(() => execution);
        else await Assert.ThrowsAsync<InvalidDataException>(() => execution);
        Assert.IsNotNull(receiver);
        Assert.IsFalse(receiver.IsAlive);
    }

    [TestMethod, DoNotParallelize]
    [DataRow(false)]
    [DataRow(true)]
    public async Task HardwareReceiveThreadLivesOnlyForItsSession(bool software)
    {
        var tap = new GraphicsThreadTap();
        await using var session = new HvRdpSession(new()
        {
            VmId = Guid.NewGuid(), EnhancedMode = true, Width = 640, Height = 480,
            ForceSoftwareRendering = software, PacketTap = tap
        });
        bool hardware = session.EnsureGfxPipeline()!.IsHardwareD3D11;
        using var input = new AsyncPipeStream();
        using var output = new MemoryStream();
        var ready = new TaskCompletionSource<uint>(TaskCreationOptions.RunContinuationsAsynchronously);
        session.GfxCapsConfirmed += v => ready.TrySetResult(v);
        var run = session.RunSteadyStateForTestingAsync(input, output, 1007, 1003, 1008, 0x000103EAu, new ushort[] { 1004 });
        input.Enqueue(BuildDrdynvcCreateRequestTpkt(1007, 1004, 1, RdpgfxChannel.DvcChannelName));
        input.Enqueue(BuildDrdynvcZgfxUncompressedTpkt(1007, 1004, 1, BuildRdpgfxCapsConfirmPdu(RdpgfxCapVersions.V81, RdpgfxCapsFlags.SmallCache)));
        Assert.AreEqual(RdpgfxCapVersions.V81, await ready.Task.WaitAsync(TimeSpan.FromSeconds(10)));
        input.Enqueue(BuildDrdynvcZgfxUncompressedTpkt(1007, 1004, 1, BuildRdpgfxCapsResetPdu()));
        input.Enqueue(BuildMcsDisconnectProviderUltimatumTpkt(reason: 1));
        input.Complete();

        Assert.AreEqual(HvRdpErrorCode.None, (await run.WaitAsync(TimeSpan.FromSeconds(10))).ErrorCode);
        await session.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.AreEqual(3, tap.Receivers.Count);
        if (hardware)
        {
            var thread = tap.Receivers[0].Thread;
            Assert.IsFalse(tap.Receivers[0].Pool);
            Assert.IsTrue(tap.Receivers.TrueForAll(t => ReferenceEquals(thread, t.Thread)));
            Assert.IsFalse(thread.IsAlive);
        }
        else
        {
            Assert.IsFalse(tap.Receivers.Exists(t => t.Name == "HvRDP graphics receive"));
        }
    }
}

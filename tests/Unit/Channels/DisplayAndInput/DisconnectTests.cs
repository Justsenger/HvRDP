using System.Diagnostics;
using System.Threading.Channels;
using HvRDP.Memory;
using HvRDP.Protocol;
using Button = HvRDP.HvRdpPointerButton;
using Kind = HvRDP.Memory.OutboundCommandKind;

namespace HvRDP.Tests.DisplayAndInput;

[TestClass]
[DoNotParallelize]
public sealed class DisconnectTests
{
    private sealed class Writer : MemoryStream
    {
        internal readonly TaskCompletionSource Blocked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly Channel<byte[]> Written = Channel.CreateUnbounded<byte[]>();
        internal volatile bool Active;
        internal volatile int BlockAt;
        internal byte[]? Attempt;
        internal long CancelTick;
        private int _index;

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken = default)
        {
            if (!Active) return;
            byte[] packet = bytes.ToArray();
            if (++_index == BlockAt)
            {
                Attempt = packet;
                Blocked.TrySetResult();
                try
                {
                    await Resume.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
                }
                catch (OperationCanceledException e) when (e.CancellationToken == cancellationToken && cancellationToken.IsCancellationRequested)
                {
                    CancelTick = Stopwatch.GetTimestamp();
                    throw;
                }
            }
            Written.Writer.TryWrite(packet);
        }

        internal Task<byte[]> ReadPacket() => Written.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
    }

    private static async Task Connect(SessionRuntime runtime, MemoryPeer peer, Writer writer)
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        runtime.Connected += _ => started.TrySetResult();
        runtime.StartCore(() => (peer.Pipe, writer));
        peer.Activate(1004, 1920, 1080);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        runtime.PresentDesktop(1920, 1080);
        writer.Active = true;
    }

    private static byte[] Pointer(Button button, bool down, bool relative)
        => FastPathCodec.EncodeInputCommand(relative
            ? new OutboundCommand { Kind = Kind.RelativePointer, Button = button, Down = down,
                DeltaX = (short)(down ? -15 : 0), DeltaY = (short)(down ? 22 : 0) }
            : new OutboundCommand { Kind = Kind.AbsolutePointer, Button = button, Down = down,
                X = (ushort)(down ? 1500 : 799), Y = (ushort)(down ? 900 : 599) });

    private static async Task Hold(SessionRuntime runtime, Writer writer, Button button, bool relative)
    {
        Assert.IsTrue(relative
            ? runtime.Input.SendRelativePointer(-15, 22, button, true)
            : runtime.Input.SendPointer(1500, 900, button, true));
        CollectionAssert.AreEqual(Pointer(button, true, relative), await writer.ReadPacket());
    }

    [TestMethod]
    [DataRow(Button.Left, false)]
    [DataRow(Button.XButton1, false)]
    [DataRow(Button.Middle, true)]
    [DataRow(Button.XButton2, true)]
    public async Task DisconnectReleasesOnlyHeldButtonsOnce(Button button, bool relative)
    {
        using var peer = new MemoryPeer();
        using var writer = new Writer();
        await using var runtime = new SessionRuntime(Offline.Options);
        await Connect(runtime, peer, writer);
        await Hold(runtime, writer, button, relative);
        await Hold(runtime, writer, Button.Right, false);
        runtime.PresentDesktop(800, 600);
        Assert.IsTrue(runtime.Input.SendPointer(1500, 900, Button.Right));
        CollectionAssert.AreEqual(Pointer(Button.Right, false, false), await writer.ReadPacket());
        var first = runtime.DisposeAsync().AsTask();
        var second = runtime.DisposeAsync().AsTask();
        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsTrue(writer.Written.Reader.TryRead(out var up));
        CollectionAssert.AreEqual(Pointer(button, false, relative), up);
        Assert.IsFalse(writer.Written.Reader.TryPeek(out _));
        Assert.IsFalse(runtime.Input.SendPause());
        Assert.IsFalse(runtime.Input.SendPointer(1, 1));
    }

    [TestMethod]
    [DataRow(Button.Left, false)]
    [DataRow(Button.XButton2, false)]
    [DataRow(Button.Right, true)]
    public async Task BlockedReleaseIsCancelledAfterGracePeriod(Button button, bool relative)
    {
        using var peer = new MemoryPeer();
        using var writer = new Writer { BlockAt = 2 };
        await using var runtime = new SessionRuntime(Offline.Options);
        await Connect(runtime, peer, writer);
        await Hold(runtime, writer, button, relative);
        runtime.PresentDesktop(800, 600);
        long start = Stopwatch.GetTimestamp();
        var dispose = runtime.DisposeAsync().AsTask();
        await writer.Blocked.Task.WaitAsync(TimeSpan.FromSeconds(5));
        CollectionAssert.AreEqual(Pointer(button, false, relative), writer.Attempt);
        await dispose.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsTrue(writer.CancelTick != 0, "The write must observe cancellation.");
        var elapsed = Stopwatch.GetElapsedTime(start, writer.CancelTick);
        // Measure cancellation at the write, excluding teardown. Allow timer resolution and scheduling jitter.
        Assert.IsTrue(elapsed.TotalMilliseconds is >= 125 and < 750, $"150 ms release grace took {elapsed}.");
        Assert.IsFalse(writer.Written.Reader.TryPeek(out _));
    }

    [TestMethod]
    [DataRow(255, false)]
    [DataRow(256, false)]
    [DataRow(255, true)]
    [DataRow(256, true)]
    public async Task SaturationMustNotLoseReleaseOnPromptWriterRecovery(int occupied, bool explicitUp)
    {
        using var peer = new MemoryPeer();
        using var writer = new Writer { BlockAt = 2 };
        await using var runtime = new SessionRuntime(Offline.Options);
        await Connect(runtime, peer, writer);
        await Hold(runtime, writer, Button.Left, false);
        runtime.PresentDesktop(800, 600);
        Assert.IsTrue(runtime.Input.SendPause());
        await writer.Blocked.Task.WaitAsync(TimeSpan.FromSeconds(5));
        for (int i = 0; i < occupied - (explicitUp ? 1 : 0); i++)
            Assert.IsTrue(runtime.Input.SendPointer(10, 20, wheel: (short)(i % 2 == 0 ? 120 : -120)));
        if (explicitUp) Assert.IsTrue(runtime.Input.SendPointer(1500, 900, Button.Left));
        Assert.AreEqual(occupied, runtime.Run.Outbound.Count);
        var dispose = runtime.DisposeAsync().AsTask();
        writer.Resume.TrySetResult();
        await dispose.WaitAsync(TimeSpan.FromSeconds(5));
        var release = Pointer(Button.Left, false, false);
        int releases = 0;
        while (writer.Written.Reader.TryRead(out var packet))
            if (packet.AsSpan().SequenceEqual(release)) releases++;
        Assert.AreEqual(1, releases, $"One press reached the writer, {occupied} slots occupied at teardown.");
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task AcceptedModifierUpMustReachWriterOnImmediateDisconnect(bool pointerHeld)
    {
        using var peer = new MemoryPeer();
        using var writer = new Writer { BlockAt = pointerHeld ? 3 : 2 };
        await using var runtime = new SessionRuntime(Offline.Options);
        await Connect(runtime, peer, writer);
        if (pointerHeld) await Hold(runtime, writer, Button.Left, false);
        Assert.IsTrue(runtime.Input.SendScanCode(0x1d, true, true));
        CollectionAssert.AreEqual(new byte[] { 4, 4, 2, 0x1d }, await writer.ReadPacket());
        Assert.IsTrue(runtime.Input.SendPause());
        await writer.Blocked.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsTrue(runtime.Input.SendScanCode(0x1d, true, false));
        Assert.AreEqual(1, runtime.Run.Outbound.Count);
        var dispose = runtime.DisposeAsync().AsTask();
        writer.Resume.TrySetResult();
        await dispose.WaitAsync(TimeSpan.FromSeconds(5));
        int releases = 0;
        while (writer.Written.Reader.TryRead(out var packet))
            if (packet.AsSpan().SequenceEqual((ReadOnlySpan<byte>)[4, 4, 3, 0x1d])) releases++;
        Assert.AreEqual(1, releases, "A transmitted modifier-down and accepted modifier-up must remain paired.");
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task AcceptedKeysAndClicksRemainOrderedThroughBlockedWriter(bool relative)
    {
        using var peer = new MemoryPeer();
        using var writer = new Writer { BlockAt = 1 };
        await using var runtime = new SessionRuntime(Offline.Options);
        await Connect(runtime, peer, writer);
        Assert.IsTrue(runtime.Input.SendPause());
        await writer.Blocked.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var input = runtime.Input;
        List<byte[]> expected = [[16, 10, 4, 0x1d, 0, 0x45, 5, 0x1d, 1, 0x45]];
        for (int i = 0; i < 32; i++)
        {
            foreach (bool down in (ReadOnlySpan<bool>)[true, false])
            {
                for (int n = 1; n <= 64; ++n)
                    Assert.IsTrue(relative ? input.SendRelativePointer(1, -1) : input.SendPointer((ushort)n, 77));
                expected.Add(FastPathCodec.EncodeInputCommand(relative
                    ? new OutboundCommand { Kind = Kind.RelativePointer, DeltaX = 64, DeltaY = -64 }
                    : new OutboundCommand { Kind = Kind.AbsolutePointer, X = 64, Y = 77 }));
                Assert.IsTrue(input.SendScanCode((ushort)(i + 1), false, down));
                expected.Add([4, 4, (byte)(down ? 0 : 1), (byte)(i + 1)]);
                Assert.IsTrue(input.SendPointer(50, 60, Button.Left, down));
                expected.Add(FastPathCodec.EncodeInputCommand(new OutboundCommand
                    { Kind = Kind.AbsolutePointer, X = 50, Y = 60, Button = Button.Left, Down = down }));
                Assert.IsTrue(input.SendPointer(50, 60, wheel: 120));
                expected.Add(FastPathCodec.EncodeInputCommand(new OutboundCommand
                    { Kind = Kind.AbsolutePointer, X = 50, Y = 60, Wheel = 120 }));
            }
        }
        Assert.AreEqual(256, runtime.Run.Outbound.Count);
        writer.Resume.TrySetResult();
        await VerifyAsync().WaitAsync(TimeSpan.FromSeconds(5));
        await runtime.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsFalse(writer.Written.Reader.TryPeek(out _));

        async Task VerifyAsync()
        {
            for (int i = 0; i < expected.Count; i++)
                CollectionAssert.AreEqual(expected[i], await writer.ReadPacket(), $"Write {i}");
        }
    }
}

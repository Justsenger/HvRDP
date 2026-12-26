using HvRDP.Memory;
using Button = HvRDP.HvRdpPointerButton;
using Kind = HvRDP.Memory.OutboundCommandKind;
using Op = HvRDP.Memory.OutboundItem.Operation;

namespace HvRDP.Tests.DisplayAndInput;

[TestClass]
public sealed class QueueStormTests
{
    private static void AdvanceHead(OutboundQueue q, int count)
    {
        for (int i = 0; i < count; i++)
        {
            Assert.IsTrue(q.TryEnqueueScanCode(30, false, true));
            Assert.AreEqual((ushort)30, Offline.Read(q).Code);
        }
    }

    private static OutboundCommand Motion(bool relative, int index) => relative
        ? new() { Kind = Kind.RelativePointer, DeltaX = (short)(index % 5 + 1), DeltaY = -2 }
        : new() { Kind = Kind.AbsolutePointer, X = (ushort)(index % 1920), Y = (ushort)(index % 1080) };

    private static bool Move(OutboundQueue q, OutboundCommand move) => move.Kind == Kind.RelativePointer
        ? q.TryEnqueueRelativePointer(move.DeltaX, move.DeltaY, Button.None, false, 0, 1920, 1080)
        : q.TryEnqueueAbsolutePointer(move.X, move.Y, Button.None, false, 0, 1920, 1080);

    private static OutboundCommand Barrier(int index, bool relative)
    {
        var pointer = relative ? Kind.RelativePointer : Kind.AbsolutePointer;
        var button = (index / 12 % 2) == 0 ? Button.Left : Button.XButton2;
        return (index % 12) switch
        {
            0 or 1 => new() { Kind = Kind.ScanCode, Code = (ushort)(30 + index / 12), Down = index % 2 == 0 },
            2 or 3 => new() { Kind = pointer, Button = button, Down = index % 2 == 0 },
            4 or 5 => new() { Kind = pointer, Wheel = (short)(index % 2 == 0 ? 255 : -255) },
            6 or 7 => new() { Kind = pointer, HorizontalWheel = (short)(index % 2 == 0 ? -120 : 120) },
            8 or 9 => new() { Kind = Kind.UnicodeKey, Code = (ushort)(0x4e00 + index / 12), Down = index % 2 == 0 },
            10 => new() { Kind = Kind.PauseKey },
            _ => new() { Kind = Kind.KeyboardSync, Toggles = (uint)(index / 12) }
        };
    }

    [TestMethod]
    [DataRow(false, 0)]
    [DataRow(false, 1)]
    [DataRow(false, 255)]
    [DataRow(true, 0)]
    [DataRow(true, 1)]
    [DataRow(true, 255)]
    public void ThousandsOfMovesAtCapacityOnlyChangeSameKindTail(bool relative, int head)
    {
        using var q = new OutboundQueue();
        AdvanceHead(q, head);
        var expected = new OutboundCommand[256];
        for (int i = 0; i < 256; i++)
        {
            expected[i] = i % 2 == 0 ? Barrier(i / 2, relative) : Motion(relative, i);
            Assert.IsTrue(q.TryEnqueue(expected[i]));
        }

        for (int i = 0; i < 20000; ++i)
        {
            var next = Motion(relative, i);
            Assert.IsTrue(Move(q, next));
            if (relative)
            {
                expected[^1].DeltaX = (short)Math.Min(short.MaxValue, expected[^1].DeltaX + next.DeltaX);
                expected[^1].DeltaY = (short)Math.Max(short.MinValue, expected[^1].DeltaY + next.DeltaY);
            }
            else expected[^1] = next;
        }
        Assert.AreEqual(256, q.Count);
        Assert.IsFalse(Move(q, Motion(!relative, 1)));
        Assert.IsFalse(q.TryEnqueueScanCodes([new(0x1d, true, true), new(0x1d, true, false)]));
        for (int i = 0; i < 256; ++i) Assert.AreEqual(expected[i], Offline.Read(q), $"slot {i}");
        Assert.IsFalse(q.TryDequeue(out _));
    }

    [TestMethod]
    [DataRow(32767, -32768, 1, -1, 32767, -32768)]
    [DataRow(-32768, 32767, -32768, 32767, -32768, 32767)]
    [DataRow(32766, -32767, 1, -1, 32767, -32768)]
    [DataRow(32767, -32768, -32768, 32767, -1, -1)]
    [DataRow(20000, -15000, -20000, 15000, 0, 0)]
    public void RelativeSaturationDoesNotCarryOverflowDebt(int x, int y, int dx, int dy, int sx, int sy)
    {
        using var q = new OutboundQueue();
        for (int i = 0; i < 255; ++i) Assert.IsTrue(q.TryEnqueueScanCode(30, false, i % 2 == 0));
        bool Send(int a, int b) => q.TryEnqueueRelativePointer((short)a, (short)b, Button.None, false, 0, 800, 600);
        Assert.IsTrue(Send(x, y));
        Assert.IsTrue(Send(dx, dy));
        Assert.IsTrue(Send(-Math.Sign(sx), -Math.Sign(sy)));
        for (int i = 0; i < 255; ++i) Assert.AreEqual(i % 2 == 0, Offline.Read(q).Down);
        var tail = Offline.Read(q);
        Assert.AreEqual((sx - Math.Sign(sx), sy - Math.Sign(sy)), ((int)tail.DeltaX, (int)tail.DeltaY));
        Assert.AreEqual(0, q.Count);
    }

    [TestMethod]
    [DataRow(0, false)]
    [DataRow(1, false)]
    [DataRow(2, false)]
    [DataRow(3, false)]
    [DataRow(4, false)]
    [DataRow(6, false)]
    [DataRow(8, false)]
    [DataRow(9, false)]
    [DataRow(10, false)]
    [DataRow(11, false)]
    [DataRow(0, true)]
    [DataRow(1, true)]
    [DataRow(14, true)]
    [DataRow(15, true)]
    [DataRow(5, true)]
    [DataRow(7, true)]
    public void FullRingCannotMergeAcrossFinalEvent(int index, bool relative)
    {
        using var q = new OutboundQueue();
        AdvanceHead(q, 1);
        for (int i = 0; i < 254; ++i) Assert.IsTrue(q.TryEnqueueScanCode((ushort)(i + 1), false, true));
        var first = Motion(relative, 7);
        var last = Motion(relative, 17);
        var barrier = Barrier(index, relative);
        Assert.IsTrue(Move(q, first));
        Assert.IsTrue(q.TryEnqueue(barrier));
        Assert.IsFalse(Move(q, last));
        Assert.AreEqual((ushort)1, Offline.Read(q).Code);
        Assert.IsTrue(Move(q, last));
        for (int i = 2; i <= 254; ++i) Assert.AreEqual((ushort)i, Offline.Read(q).Code);
        Assert.AreEqual(first, Offline.Read(q));
        Assert.AreEqual(barrier, Offline.Read(q));
        Assert.AreEqual(last, Offline.Read(q));
        Assert.AreEqual(0, q.Count);
    }

    [TestMethod]
    [DataRow(1, false)]
    [DataRow(63, true)]
    [DataRow(64, false)]
    [DataRow(64, true)]
    public void InlineAndHeapWritesShareExactByteQuota(int tail, bool reset)
    {
        using var q = new OutboundQueue();
        byte[] chunk = new byte[1024 * 1024];
        var packet = new OutboundItem { Kind = Op.DynamicChannelWrite, Payload = chunk, DynamicId = 7 };
        for (int i = 0; i < 31; ++i) Assert.IsTrue(q.TryEnqueue(packet));
        var gap = new OutboundItem { Kind = Op.RawChannelWrite, Payload = new byte[chunk.Length - tail] };
        Assert.IsTrue(q.TryEnqueue(gap));
        Assert.IsFalse(q.TryEnqueue(new() { Kind = Op.RawChannelWrite, Payload = new byte[tail + 1] }));
        var inline = new OutboundItem { Kind = Op.RawChannelWrite, InlineLength = tail };
        inline.Inline[tail - 1] = 0xab;
        Assert.IsTrue(q.TryEnqueue(inline));
        inline.Inline[tail - 1] = 0xcd;
        Assert.IsFalse(q.TryEnqueue(new() { Kind = Op.RawChannelWrite, InlineLength = 1 }));
        Assert.IsTrue(q.TryEnqueueScanCode(30, false, false));
        Assert.AreEqual(34, q.Count);
        if (reset)
        {
            Assert.IsNull(q.ResetForReconnect());
            for (int i = 0; i < 32; ++i) Assert.IsTrue(q.TryEnqueue(packet));
            Assert.IsFalse(q.TryEnqueue(inline));
        }
        else
        {
            Assert.IsTrue(q.TryDequeue(out var first));
            Assert.AreSame(chunk, first.Payload);
            Assert.IsTrue(q.TryEnqueue(packet));
            Assert.IsFalse(q.TryEnqueue(inline));
            for (int i = 1; i < 31; i++)
            {
                Assert.IsTrue(q.TryDequeue(out var item));
                Assert.AreSame(chunk, item.Payload);
            }
            Assert.IsTrue(q.TryDequeue(out var raw));
            Assert.AreSame(gap.Payload, raw.Payload);
            Assert.IsTrue(q.TryDequeue(out var ack));
            Assert.AreEqual((byte)0xab, ack.Inline[tail - 1]);
            Assert.AreEqual(tail, ack.InlineLength);
            Assert.IsFalse(Offline.Read(q).Down);
            Assert.IsTrue(q.TryDequeue(out var end));
            Assert.AreEqual(7u, end.DynamicId);
            Assert.AreEqual(0, q.Count);
        }
    }

    [TestMethod]
    [DataRow(0, 1)]
    [DataRow(127, 128)]
    [DataRow(254, 255)]
    public void ReconnectFindsNewestResizeAcrossWrapAndForgetsInput(int head, int last)
    {
        using var q = new OutboundQueue();
        AdvanceHead(q, head);
        for (int i = 0; i < 256; ++i)
        {
            if (i == 0 || i == last)
                Assert.IsTrue(q.TryEnqueue(new() { Kind = Op.DisplayResize, Width = 800 + 2 * i, Height = 600 + i, Scale = 125 }));
            else Assert.IsTrue(q.TryEnqueue(Barrier(i % 12, true)));
        }
        Assert.AreEqual((800 + 2 * last, 600 + last, 125u), q.ResetForReconnect());
        Assert.IsNull(q.ResetForReconnect());
        Assert.IsFalse(q.TryDequeue(out _));
        Assert.IsTrue(q.TryEnqueueScanCode(30, false, true));
        Assert.IsTrue(Offline.Read(q).Down);
    }
}

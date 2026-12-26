using HvRDP.Graphics;
using static System.Buffers.Binary.BinaryPrimitives;
using static HvRDP.Tests.MultiplexingGfx.Check;
using static HvRDP.Tests.MultiplexingGfx.GfxPdu;

namespace HvRDP.Tests.MultiplexingGfx;

[TestClass]
public sealed class FrameLifecycleTests
{
    private static byte[] AssertFramePair(GraphicsRig rig, uint id, uint decoded)
    {
        Assert.IsFalse(rig.Pipeline.IsInFrame);
        Assert.HasCount(2, rig.Sent);
        byte[] ack = rig.Sent[0], qoe = rig.Sent[1];
        Assert.AreEqual(20, ack.Length);
        Assert.AreEqual(20, qoe.Length);
        Assert.AreEqual(0x0Du, ReadUInt32LittleEndian(ack));
        Assert.AreEqual(0x16u, ReadUInt32LittleEndian(qoe));
        Assert.AreEqual(20, ReadInt32LittleEndian(ack.AsSpan(4)));
        Assert.AreEqual(20, ReadInt32LittleEndian(qoe.AsSpan(4)));
        Assert.AreEqual(0u, ReadUInt32LittleEndian(ack.AsSpan(8)));
        Assert.AreEqual(id, ReadUInt32LittleEndian(ack.AsSpan(12)));
        Assert.AreEqual(decoded, ReadUInt32LittleEndian(ack.AsSpan(16)));
        Assert.AreEqual(id, ReadUInt32LittleEndian(qoe.AsSpan(8)));
        Assert.IsLessThanOrEqualTo((ushort)65000, ReadUInt16LittleEndian(qoe.AsSpan(16)));
        Assert.IsLessThanOrEqualTo((ushort)65000, ReadUInt16LittleEndian(qoe.AsSpan(18)));
        return qoe;
    }

    [TestMethod]
    [DataRow(11u, 11u)]
    [DataRow(11u, 12u)]
    [DataRow(uint.MaxValue, 0u)]
    public void ConsecutiveStartsOnlyPublishAtEndOfLatestFrame(uint first, uint second)
    {
        using var rig = new GraphicsRig();
        rig.Confirm();
        rig.Receive(CreateSurface(1, 2, 1), Start(first), ScaledOutput(0, 0, 2, 1));
        rig.Pipeline.SolidFill(1, 1, 2, 3, [new(0, 0, 2, 1)]);
        rig.Receive(Start(second));
        Assert.IsTrue(rig.Pipeline.IsInFrame);
        Assert.IsEmpty(rig.Sent);
        using var early = rig.Compositor.ProduceNextFrame();
        Assert.IsNull(early);
        rig.Pipeline.SolidFill(1, 4, 5, 6, [new(0, 0, 2, 1)]);
        rig.Receive(End(second));
        AssertFramePair(rig, second, 1);
        using var frame = rig.Compositor.ProduceNextFrame();
        Assert.IsNotNull(frame);
        Assert.AreEqual(0xFF060504u, ReadUInt32LittleEndian(frame.Pixels));
    }

    [TestMethod]
    public void EndWithoutStartDoesNotInventTimingOrBlockNextFrame()
    {
        using var rig = new GraphicsRig();
        rig.Confirm();
        rig.Receive(End(7));
        var qoe = AssertFramePair(rig, 7, 1);
        Assert.AreEqual(0u, ReadUInt32LittleEndian(qoe.AsSpan(12)));
        Assert.AreEqual((ushort)0, ReadUInt16LittleEndian(qoe.AsSpan(16)));
        rig.Sent.Clear();
        rig.Receive(Start(8), End(8));
        AssertFramePair(rig, 8, 2);
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(0x1B)]
    [DataRow(0x0E)]
    public void EndWithoutStartCannotReusePreviousFrameTime(int boundary)
    {
        using var rig = new GraphicsRig();
        rig.Confirm();
        rig.Receive(Start(91));
        GraphicsRig.FrameStart(rig.Channel) = 1234567;
        switch (boundary)
        {
            case 0:
                rig.Receive(End(91));
                break;
            case 0x1B:
                rig.Receive(Command(0x1B));
                rig.Confirm();
                break;
            case 0x0E:
                rig.Receive(Reset());
                break;
        }
        Assert.IsFalse(rig.Pipeline.IsInFrame);
        rig.Sent.Clear();
        rig.Receive(End(92));
        var qoe = AssertFramePair(rig, 92, boundary == 0 ? 2u : 1u);
        Assert.AreEqual(0u, ReadUInt32LittleEndian(qoe.AsSpan(12)), "No StartFrame for frame 92.");
    }

    [TestMethod]
    [DataRow(0xFFFFFFFEUL, 0xFFFFFFFEu)]
    [DataRow(0xFFFFFFFFUL, 0xFFFFFFFFu)]
    [DataRow(0x100000000UL, 0u)]
    [DataRow(0x100000001UL, 1u)]
    [DataRow(0x200000000UL, 0u)]
    public void QoeSerializesLow32BitsOfLocalStartTick(ulong tick, uint expected)
    {
        using var rig = new GraphicsRig();
        rig.Confirm();
        rig.Receive(Start(27, 0x12345678));
        GraphicsRig.FrameStart(rig.Channel) = tick;
        rig.Receive(End(27));
        var qoe = AssertFramePair(rig, 27, 1);
        Assert.AreEqual(expected, ReadUInt32LittleEndian(qoe.AsSpan(12)));
    }

    [TestMethod]
    public void FrameIdWrapDoesNotResetDecodedCount()
    {
        using var rig = new GraphicsRig();
        rig.Confirm();
        rig.Receive(Start(uint.MaxValue, uint.MaxValue), End(uint.MaxValue));
        AssertFramePair(rig, uint.MaxValue, 1);
        rig.Sent.Clear();
        rig.Receive(Start(0), End(0));
        AssertFramePair(rig, 0, 2);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void MidFrameResetRetiresSurfacesAndProgressiveContexts(bool caps)
    {
        using var rig = new GraphicsRig(codecs: true);
        rig.Confirm();
        rig.Receive(CreateSurface(1, 64, 64), CreateSurface(2, 64, 64), Start(15),
            ScaledOutput(0, 0, 64, 64), Progressive(1, 7), Progressive(2, 7));
        Assert.AreEqual(2, rig.Codecs!.ProgressiveContexts);
        var old = rig.Surface(1);
        Assert.IsTrue(old.HasContent);
        Assert.IsTrue(rig.Pipeline.IsInFrame);
        Assert.IsTrue(rig.Store.HasMappedSurface);
        Assert.IsTrue(rig.Pipeline.SurfaceToCache(1, 12, 3, new(0, 0, 1, 1)));
        byte blue = old.CpuMirror![0];
        Assert.AreNotEqual((byte)0, blue);

        rig.Receive(caps ? Command(0x1B) : Reset());
        Assert.IsFalse(rig.Pipeline.IsInFrame);
        Assert.IsNull(old.CpuMirror);
        Assert.IsNull(rig.Store.FindSurfaceLocked(1));
        Assert.IsNull(rig.Store.FindSurfaceLocked(2));
        Assert.IsFalse(rig.Store.HasMappedSurface);
        Assert.AreEqual(0, rig.Codecs.ProgressiveContexts);
        Assert.IsFalse(rig.Pipeline.ActiveHevc);
        if (caps)
        {
            Assert.AreEqual((0u, false), rig.Updates[^1]);
            Assert.IsEmpty(rig.Resizes);
            rig.Receive(End(15), CreateSurface(1, 4, 4));
            Assert.IsNull(rig.Store.FindSurfaceLocked(1));
            Assert.AreEqual((ushort)0x12, ReadUInt16LittleEndian(rig.Sent.Single()));
            rig.Confirm();
        }
        else
        {
            Assert.AreEqual((64, 64), rig.Resizes.Single());
            Assert.HasCount(1, rig.Updates);
            Assert.IsEmpty(rig.Sent);
        }
        rig.Sent.Clear();
        rig.Receive(CreateSurface(1, 64, 64), Start(16));
        rig.Pipeline.CacheToSurface(3, 1, [(1, 1)]);
        var fresh = rig.Surface(1);
        Assert.AreEqual(!caps, fresh.HasContent);
        Assert.AreEqual(caps ? (byte)0 : blue, fresh.CpuMirror![fresh.CpuStride + 4]);
        rig.Receive(Progressive(1, 7), End(16));
        Assert.AreEqual(1, rig.Codecs.ProgressiveContexts);
        AssertFramePair(rig, 16, 1);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void ClearCodecColumnPersistsOnlyAcrossGraphicsResize(bool caps)
    {
        using var rig = new GraphicsRig(codecs: true);
        rig.Confirm();
        rig.Receive(CreateSurface(1, 1, 6), Start(21),
            Wire(RdpgfxCodecIds.ClearCodec, 1, 6, ClearCodecResetTests.Band(0, 1)));
        var before = rig.Surface(1).CpuMirror!.ToArray();
        Assert.AreEqual((byte)50, before[0]);
        rig.Receive(caps ? Command(0x1B) : Reset());
        if (caps) rig.Confirm();
        var reference = ClearCodecResetTests.Band(1, 1, 0, shortHit: true);
        // An empty short column paints the band background. Distinguish it from both
        // a stale cache hit and an untouched, opaque black surface.
        reference[22] = 9;
        reference[23] = 8;
        reference[24] = 7;
        rig.Receive(CreateSurface(1, 1, 6), Start(22),
            Wire(RdpgfxCodecIds.ClearCodec, 1, 6, reference), End(22));
        var fresh = rig.Surface(1);
        Assert.IsTrue(fresh.HasContent);
        if (caps)
        {
            for (int y = 0; y < 6; y++)
                Assert.AreEqual(0xFF070809u, ReadUInt32LittleEndian(fresh.CpuMirror.AsSpan(y * 4)));
        }
        else CollectionAssert.AreEqual(before, fresh.CpuMirror);
    }

    [TestMethod]
    [DataRow(3, 1)]
    [DataRow(10, 0)]
    public void ContextDeletionScopesByIdOrWholeSurface(int command, int remaining)
    {
        using var rig = new GraphicsRig(codecs: true);
        rig.Confirm();
        rig.Receive(CreateSurface(1, 64, 64), Start(1), Progressive(1, 1), Progressive(1, 2));
        Assert.AreEqual(2, rig.Codecs!.ProgressiveContexts);
        rig.Receive(command == 3 ? Command(3, [1, 0, 1, 0, 0, 0]) : Command(10, [1, 0]));
        Assert.AreEqual(remaining, rig.Codecs.ProgressiveContexts);
        Assert.AreEqual(command == 10, rig.Store.FindSurfaceLocked(1) is null);
        rig.Receive(End(1));
        AssertFramePair(rig, 1, 1);
    }

    [TestMethod]
    public void CloseOfSupersededInstanceDoesNotDropNewMapping()
    {
        using var rig = new GraphicsRig();
        rig.Confirm();
        rig.Receive(CreateSurface(1, 2, 2), Start(1));
        var replacement = rig.Owner.AcceptChannel(8, _ => { })!;
        replacement.OnOpen();
        try
        {
            Assert.IsFalse(rig.Pipeline.IsInFrame);
            Assert.IsNull(rig.Store.FindSurfaceLocked(1));
            var surface = rig.Create(1, 3, 3);
            rig.Pipeline.MapSurfaceToOutput(1, 0, 0, 0);
            rig.Channel.OnClose();
            Assert.AreSame(surface, rig.Store.Mappings.Single());
        }
        finally
        {
            replacement.OnClose();
        }
        Assert.IsFalse(rig.Store.HasMappedSurface);
    }

    [TestMethod]
    [DataRow(0u, 32u, 1u, HvRdpErrorCode.ProtocolViolation)]
    [DataRow(32u, 0u, 1u, HvRdpErrorCode.ProtocolViolation)]
    [DataRow(8193u, 1u, 1u, HvRdpErrorCode.ProtocolViolation)]
    [DataRow(32u, 32u, 0u, HvRdpErrorCode.ProtocolViolation)]
    [DataRow(32u, 32u, 17u, HvRdpErrorCode.ProtocolViolation)]
    [DataRow(4096u, 4096u, 1u, HvRdpErrorCode.QuotaExceeded)]
    public void InvalidResetLeavesCurrentFrameAndSurfaceIntact(uint w, uint h, uint monitors, HvRdpErrorCode error)
    {
        using var rig = new GraphicsRig();
        rig.Confirm();
        var original = rig.Create(1, 2, 2);
        rig.Receive(Start(12));
        Reject(() => rig.Receive(Reset(w, h, monitors)), error);
        Assert.IsTrue(rig.Pipeline.IsInFrame);
        Assert.AreSame(original, rig.Surface(1));
        Assert.IsEmpty(rig.Resizes);
        rig.Receive(End(12));
        AssertFramePair(rig, 12, 1);
    }

    [TestMethod]
    [DataRow(0x0B, 7)]
    [DataRow(0x0C, 3)]
    [DataRow(0x0E, 331)]
    [DataRow(0x0E, 333)]
    public void WrongCommandSizeCannotCommitFrameState(int command, int bytes)
    {
        using var rig = new GraphicsRig();
        rig.Confirm();
        if (command != 0x0B) rig.Receive(Start(1));
        Reject(() => rig.Receive(Command((ushort)command, new byte[bytes])));
        Assert.AreEqual(command != 0x0B, rig.Pipeline.IsInFrame);
        Assert.IsEmpty(rig.Sent);
    }
}

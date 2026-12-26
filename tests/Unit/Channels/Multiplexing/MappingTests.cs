using HvRDP.Graphics;
using static System.Buffers.Binary.BinaryPrimitives;
using static HvRDP.Tests.MultiplexingGfx.Check;
using static HvRDP.Tests.MultiplexingGfx.GfxPdu;

namespace HvRDP.Tests.MultiplexingGfx;

[TestClass]
public sealed class MappingTests
{
    [TestMethod]
    [DataRow(8192u, 0u, 1u, 1u)]
    [DataRow(0u, 8192u, 1u, 1u)]
    [DataRow(0u, 0u, 8192u, 1u)]
    [DataRow(0u, 0u, 1u, 8192u)]
    [DataRow(0u, 0u, 4092u, 4100u)]
    public void ScaledOutputPreservesInclusiveBounds(uint x, uint y, uint w, uint h)
    {
        using var rig = new GraphicsRig();
        rig.Confirm();
        rig.Receive(CreateSurface(1, 3, 2), ScaledOutput(x, y, w, h));
        var mapped = rig.Store.Mappings.Single();
        Assert.IsNull(mapped.WindowId);
        Assert.AreEqual(((int)x, (int)y), (mapped.OriginX, mapped.OriginY));
        Assert.AreEqual(((int)w, (int)h), (mapped.TargetWidth, mapped.TargetHeight));
        Assert.AreEqual((3, 2), (mapped.SourceWidth, mapped.SourceHeight));
    }

    [TestMethod]
    [DataRow(8193u, 0u, 1u, 1u)]
    [DataRow(0u, 8193u, 1u, 1u)]
    [DataRow(uint.MaxValue, 0u, 1u, 1u)]
    [DataRow(0u, 0u, 0u, 1u)]
    [DataRow(0u, 0u, 1u, 0u)]
    [DataRow(0u, 0u, 8193u, 1u)]
    [DataRow(0u, 0u, 1u, 8193u)]
    [DataRow(0u, 0u, 4096u, 4096u)]
    public void InvalidScaledOutputDoesNotReplaceWindow(uint x, uint y, uint w, uint h)
    {
        using var rig = new GraphicsRig();
        rig.Confirm();
        rig.Receive(CreateSurface(1, 3, 2), Window(1, 71, 2, 2));
        Reject(() => rig.Receive(ScaledOutput(x, y, w, h)));
        var mapped = rig.Store.Mappings.Single();
        Assert.AreEqual(71UL, mapped.WindowId);
        Assert.AreEqual((2, 2), (mapped.TargetWidth, mapped.TargetHeight));
    }

    [TestMethod]
    [DataRow(0u, 2u)]
    [DataRow(3u, 0u)]
    [DataRow(4u, 2u)]
    [DataRow(3u, 3u)]
    [DataRow(8193u, 1u)]
    public void WindowSourceCannotExceedNativeSurfaceOrBeEmpty(uint w, uint h)
    {
        using var rig = new GraphicsRig();
        rig.Confirm();
        rig.Receive(CreateSurface(1, 3, 2));
        Reject(() => rig.Receive(Window(1, 1, w, h)));
        Assert.IsFalse(rig.Store.HasMappedSurface);
    }

    [TestMethod]
    [DataRow(0u, 1u)]
    [DataRow(1u, 0u)]
    [DataRow(8193u, 1u)]
    [DataRow(1u, 8193u)]
    [DataRow(4096u, 4096u)]
    public void ScaledWindowTargetHasIndependentBounds(uint w, uint h)
    {
        using var rig = new GraphicsRig();
        rig.Confirm();
        rig.Receive(CreateSurface(1, 3, 2));
        Reject(() => rig.Receive(Window(1, 2, 2, 2, (w, h))));
        Assert.IsFalse(rig.Store.HasMappedSurface);
    }

    [TestMethod]
    public void WindowKeyUsesAll64BitsAndRebindsOnlyItsOwnSurface()
    {
        const ulong low = 0x89ABCDEF;
        const ulong high = 0xFFFFFFFF89ABCDEF;
        using var rig = new GraphicsRig();
        rig.Confirm();
        rig.Receive(CreateSurface(1, 3, 2), CreateSurface(2, 2, 2), CreateSurface(3, 2, 1),
            Window(1, low, 2, 2), Window(2, high, 1, 2), Window(3, high, 2, 1));
        Assert.HasCount(2, rig.Store.Mappings);
        Assert.AreSame(rig.Surface(1), rig.Store.Mappings.Single(s => s.WindowId == low));
        Assert.AreSame(rig.Surface(3), rig.Store.Mappings.Single(s => s.WindowId == high));
        Assert.IsNotNull(rig.Surface(2).CpuMirror);
    }

    [TestMethod]
    [DataRow(0x15, 17)]
    [DataRow(0x17, 19)]
    [DataRow(0x18, 25)]
    public void MappingOneByteShortCannotConsumeNextCommand(int command, int length)
    {
        using var rig = new GraphicsRig();
        rig.Confirm();
        rig.Receive(CreateSurface(1, 3, 2));
        byte[] valid = command switch
        {
            0x15 => Window(1, 1, 2, 2),
            0x17 => ScaledOutput(1, 1, 2, 2),
            _ => Window(1, 1, 2, 2, (3, 3))
        };
        Reject(() => rig.Receive(Command((ushort)command, valid[8..(8 + length)]), Start(1)));
        Assert.IsFalse(rig.Store.HasMappedSurface);
        Assert.IsFalse(rig.Pipeline.IsInFrame);
    }

    [TestMethod]
    [DataRow(false, 0, 0, 4, 4, "1122112233443344")]
    [DataRow(false, 2, 2, 4, 4, "0000000000110011")]
    [DataRow(false, 3, 3, 2, 2, "0000000000000001")]
    [DataRow(false, 4, 0, 2, 2, "0000000000000000")]
    [DataRow(false, 0, 4, 2, 2, "0000000000000000")]
    [DataRow(true, 0, 0, 1, 1, "4")]
    [DataRow(true, 0, 0, 2, 2, "1234")]
    [DataRow(true, 0, 0, 3, 3, "122344344")]
    public void MappedPixelsUseSourceCentersAndClipToOutput(bool window, int x, int y, int w, int h, string blue)
    {
        using var rig = new GraphicsRig();
        rig.Confirm();
        rig.Receive(Reset(4, 4), CreateSurface(1, 2, 2), Start(1));
        byte[] native = [1, 0, 0, 255, 2, 0, 0, 255, 3, 0, 0, 255, 4, 0, 0, 255];
        var mapping = window
            ? Window(1, 123, 2, 2, ((uint)w, (uint)h))
            : ScaledOutput((uint)x, (uint)y, (uint)w, (uint)h);
        rig.Receive(Wire(RdpgfxCodecIds.Uncompressed, 2, 2, native), mapping, End(1));
        using var frame = rig.Compositor.ProduceNextFrame();
        Assert.IsNotNull(frame);
        Assert.AreEqual(window ? (w, h) : (4, 4), (frame.Width, frame.Height));
        Assert.AreEqual(blue.Length, frame.Width * frame.Height);
        for (int row = 0; row < frame.Height; row++)
        for (int col = 0; col < frame.Width; col++)
        {
            uint expected = 0xFF000000u + (uint)(blue[row * frame.Width + col] - '0');
            Assert.AreEqual(expected, ReadUInt32LittleEndian(frame.Pixels[(row * frame.Stride + col * 4)..]),
                $"Pixel ({col}, {row})");
        }
        CollectionAssert.AreEqual(native, rig.Surface(1).CpuMirror);
    }

    [TestMethod]
    public void UnscaledWindowUsesNativeStrideWhenCroppingPadding()
    {
        using var rig = new GraphicsRig();
        rig.Confirm();
        byte[] padded = [1, 0, 0, 255, 2, 0, 0, 255, 99, 0, 0, 255,
                         3, 0, 0, 255, 4, 0, 0, 255, 98, 0, 0, 255];
        rig.Receive(CreateSurface(1, 3, 2), Start(1), Window(1, ulong.MaxValue, 2, 2),
            Wire(RdpgfxCodecIds.Uncompressed, 3, 2, padded), End(1));
        using var frame = rig.Compositor.ProduceNextFrame();
        Assert.IsNotNull(frame);
        Assert.AreEqual((2, 2), (frame.Width, frame.Height));
        Assert.IsTrue(frame.Pixels[..8].SequenceEqual(padded.AsSpan(0, 8)));
        Assert.IsTrue(frame.Pixels.Slice(frame.Stride, 8).SequenceEqual(padded.AsSpan(12, 8)));
    }
}

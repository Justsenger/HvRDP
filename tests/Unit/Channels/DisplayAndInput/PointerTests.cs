using HvRDP.Memory;
using HvRDP.Protocol;
using Button = HvRDP.HvRdpPointerButton;
using Kind = HvRDP.Memory.OutboundCommandKind;

namespace HvRDP.Tests.DisplayAndInput;

[TestClass]
public sealed class PointerTests
{
    [TestMethod]
    [DataRow(Button.Left, 1500, 900)]
    [DataRow(Button.XButton1, 1500, 900)]
    [DataRow(Button.XButton2, 1500, 900)]
    [DataRow(Button.Right, 800, 599)]
    [DataRow(Button.Middle, 799, 600)]
    [DataRow(Button.Left, 799, 599)]
    [DataRow(Button.XButton2, 1919, 1079)]
    public Task ShrinkClampsOnlyTheReleaseAndPreservesThePress(Button button, int x, int y)
        => Offline.CheckInput(runtime =>
        {
            var input = runtime.Input;
            Assert.IsTrue(input.SendPointer((ushort)x, (ushort)y, button, true));
            runtime.PresentDesktop(800, 600);
            if (x >= 800 || y >= 600)
            {
                Assert.IsFalse(input.SendPointer((ushort)x, (ushort)y, button, true));
                Assert.IsFalse(input.SendPointer((ushort)x, (ushort)y));
                Assert.IsFalse(input.SendPointer((ushort)x, (ushort)y, wheel: 120));
            }
            Assert.IsTrue(input.SendPointer((ushort)x, (ushort)y, button));
            Assert.IsTrue(input.SendPointer(7, 8));
            var q = runtime.Run.Outbound;
            Assert.AreEqual(3, q.Count);
            var down = Offline.Read(q);
            var up = Offline.Read(q);
            Assert.AreEqual((button, true, x, y), (down.Button, down.Down, (int)down.X, (int)down.Y));
            Assert.AreEqual((button, false, Math.Min(x, 799), Math.Min(y, 599)),
                (up.Button, up.Down, (int)up.X, (int)up.Y));
            var move = Offline.Read(q);
            Assert.IsTrue(move.IsPureAbsoluteMove);
            Assert.AreEqual((7, 8), ((int)move.X, (int)move.Y));
        });

    [TestMethod]
    [DataRow(0x0010, true, true, false, true)]
    [DataRow(0x0080, true, true, true, false)]
    [DataRow(0x0004, false, true, true, true)]
    [DataRow(0x0100, true, false, true, true)]
    [DataRow(0x0194, false, false, false, false)]
    [DataRow(0x0028, false, false, false, false)]
    [DataRow(0x0008, true, true, true, true)]
    [DataRow(0x0020, true, true, true, true)]
    [DataRow(0, true, true, true, true)]
    public Task CapabilityLossBlocksOnlyAffectedCommandsAtBothGates(int removed, bool mouseX,
        bool horizontal, bool unicode, bool relative)
        => Offline.CheckInput(runtime =>
        {
            var input = runtime.Input;
            bool fast = removed != 0x28;
            Assert.AreEqual(unicode, input.SupportsUnicodeInput);
            Assert.AreEqual(relative, input.SupportsRelativePointer);
            void Check(bool accepted, bool expected, OutboundCommand command)
            {
                Assert.AreEqual(expected, accepted, command.Kind.ToString());
                Assert.AreEqual(expected, runtime.AllowsFastInput(command));
                if (accepted) Assert.AreEqual(command, Offline.Read(runtime.Run.Outbound));
                Assert.AreEqual(0, runtime.Run.Outbound.Count);
            }
            Check(input.SendPointer(0, 0, Button.XButton1), mouseX, new() { Kind = Kind.AbsolutePointer, Button = Button.XButton1 });
            Check(input.SendPointer(0, 0, Button.XButton2), mouseX, new() { Kind = Kind.AbsolutePointer, Button = Button.XButton2 });
            Check(input.SendPointer(0, 0, horizontalWheel: -120), horizontal, new() { Kind = Kind.AbsolutePointer, HorizontalWheel = -120 });
            Check(input.SendPointer(0, 0, wheel: 120), fast, new() { Kind = Kind.AbsolutePointer, Wheel = 120 });
            Check(input.SendRelativePointer(0, 0, Button.XButton2), relative && mouseX, new() { Kind = Kind.RelativePointer, Button = Button.XButton2 });
            Check(input.SendRelativePointer(0, 0, horizontalWheel: 255), relative && horizontal,
                new() { Kind = Kind.RelativePointer, HorizontalWheel = 255 });
            Check(input.SendRelativePointer(-20, 30), relative, new() { Kind = Kind.RelativePointer, DeltaX = -20, DeltaY = 30 });
            Check(input.SendUnicodeKey(0xd800, true), unicode, new() { Kind = Kind.UnicodeKey, Code = 0xd800, Down = true });
            Check(input.SendUnicodeKey(0xdc00, false), unicode, new() { Kind = Kind.UnicodeKey, Code = 0xdc00 });
            Assert.IsFalse(input.SendUnicodeKey(0, true));
            Check(input.SendPause(), fast, new() { Kind = Kind.PauseKey });
        }, (ushort)(0x1bd & ~removed));

    [TestMethod]
    public Task BasicSessionHasNoEnhancedOnlyInput()
        => Offline.CheckInput(runtime =>
        {
            Assert.IsFalse(runtime.Input.SupportsUnicodeInput);
            Assert.IsFalse(runtime.Input.SupportsRelativePointer);
            Assert.IsFalse(runtime.Input.SendRelativePointer(0, 1));
            Assert.IsFalse(runtime.Input.SendUnicodeKey(65, false));
            Assert.IsFalse(runtime.Input.RequestResize(800, 600));
            Assert.IsTrue(runtime.Input.SendScanCode(30, false, true));
            Assert.IsTrue(runtime.Input.SendPointer(799, 599));
            Assert.AreEqual(2, runtime.Run.Outbound.Count);
        }, enhanced: false);

    [TestMethod]
    [DataRow(Button.None, false, 255, 0, true)]
    [DataRow(Button.None, false, -255, 0, true)]
    [DataRow(Button.None, false, 0, -255, true)]
    [DataRow(Button.None, false, 0, 255, true)]
    [DataRow(Button.None, false, 256, 0, false)]
    [DataRow(Button.None, false, -256, 0, false)]
    [DataRow(Button.None, false, 0, 256, false)]
    [DataRow(Button.None, false, 0, -256, false)]
    [DataRow(Button.None, false, 1, -1, false)]
    [DataRow(Button.None, true, 0, 0, false)]
    [DataRow(Button.Left, true, 120, 0, false)]
    [DataRow(Button.XButton2, false, 0, 120, false)]
    [DataRow((Button)3, false, 0, 0, false)]
    public void InvalidMotionCannotMutateAnExistingTail(Button button, bool down, int wheel, int horizontal, bool valid)
    {
        using var q = new OutboundQueue();
        Assert.IsTrue(q.TryEnqueueAbsolutePointer(20, 20, Button.None, false, 0, 800, 600));
        Assert.AreEqual(valid, q.TryEnqueueAbsolutePointer(30, 40, button, down, (short)wheel, 800, 600, (short)horizontal));
        Assert.AreEqual(valid, q.TryEnqueueRelativePointer(-1, 1, button, down, (short)wheel, 800, 600, (short)horizontal));
        var prior = Offline.Read(q);
        Assert.AreEqual((20, 20), ((int)prior.X, (int)prior.Y));
        if (valid)
        {
            var absolute = Offline.Read(q);
            Assert.IsFalse(absolute.IsPureAbsoluteMove);
            Assert.AreEqual((wheel, horizontal), ((int)absolute.Wheel, (int)absolute.HorizontalWheel));
            var relative = Offline.Read(q);
            Assert.IsFalse(relative.IsPureRelativeMove);
            Assert.AreEqual((wheel, horizontal), ((int)relative.Wheel, (int)relative.HorizontalWheel));
            byte[] split = FastPathCodec.EncodeInputCommand(relative);
            Assert.AreEqual(16, split.Length);
            Assert.AreEqual((byte)8, split[0]);
            Assert.AreEqual((-1, 1), ((int)BitConverter.ToInt16(split, 5), (int)BitConverter.ToInt16(split, 7)));
            Assert.AreEqual(0, BitConverter.ToInt32(split, 12));
        }
        Assert.AreEqual(0, q.Count);
    }
}

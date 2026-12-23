using HvRDP.Memory;
using HvRDP.Protocol;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace HvRDP.GoldenTests;

[TestClass]
public sealed class ExtendedInputTests
{
    [TestMethod]
    public void MouseXAndHorizontalWheelWireBytes()
    {
        static byte[] Packet(HvRdpPointerButton button, bool down, short wheel, bool relative = false)
            => FastPathCodec.EncodeInputCommand(new OutboundCommand
            {
                Kind = relative ? OutboundCommandKind.RelativePointer : OutboundCommandKind.AbsolutePointer,
                Button = button, Down = down, HorizontalWheel = wheel,
            });
        CollectionAssert.AreEqual(new byte[] { 4,9,0x40,1,128,0,0,0,0 }, Packet(HvRdpPointerButton.XButton1, true, 0));
        CollectionAssert.AreEqual(new byte[] { 4,9,0x40,2,0,0,0,0,0 }, Packet(HvRdpPointerButton.XButton2, false, 0));
        CollectionAssert.AreEqual(new byte[] { 4,9,0xa0,2,128,0,0,0,0 }, Packet(HvRdpPointerButton.XButton2, true, 0, true));
        CollectionAssert.AreEqual(new byte[] { 4,9,0x20,120,4,0,0,0,0 }, Packet(0, false, 120));
        CollectionAssert.AreEqual(new byte[] { 4,9,0xa0,136,5,0,0,0,0 }, Packet(0, false, -120, true));
    }
}

using HvRDP.Memory;
using HvRDP.Protocol;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace HvRDP.FuzzTests;

[TestClass]
public sealed class ExtendedInputFuzzTests
{
    [TestMethod]
    public void AxesButtonsAndSignedWheelDomains()
    {
        var rng = new Random(17763);
        for (int i = 0; i < 10000; i++)
        {
            short x = (short)rng.Next(-300, 301);
            short y = i % 2 == 0 ? (short)0 : (short)rng.Next(-300, 301);
            var button = i % 3 == 0 ? (HvRdpPointerButton)rng.Next(32) : 0;
            bool down = i % 7 == 0;
            bool ok = Enum.IsDefined(button) && Math.Abs(x) <= 255 && Math.Abs(y) <= 255 &&
                (button != 0 ? x == 0 && y == 0 : !down && x * y == 0);
            byte[] packet = FastPathCodec.EncodeInputCommand(new OutboundCommand
            {
                Kind = OutboundCommandKind.RelativePointer, Button = button, Down = down, HorizontalWheel = x, Wheel = y
            });
            Assert.AreEqual(ok, packet.Length != 0);
            if (ok && (x != 0 || y != 0))
            {
                int flags = BitConverter.ToUInt16(packet, 3);
                Assert.AreEqual(x != 0 ? 1024 : 512, flags & ~511);
                Assert.AreEqual(x + y, (flags & 511) << 23 >> 23);
            }
        }
    }
}

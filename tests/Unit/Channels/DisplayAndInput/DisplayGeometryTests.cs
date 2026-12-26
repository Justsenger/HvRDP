using System.Buffers.Binary;
using System.Numerics;
using HvRDP.Channels;

namespace HvRDP.Tests.DisplayAndInput;

[TestClass]
public sealed class DisplayGeometryTests
{
    [TestMethod]
    [DataRow(1u, 1920u, 1080u)]
    [DataRow(1u, 1u, 2073599u)]
    [DataRow(1u, 1u, 2073601u)]
    [DataRow(3u, 640u, 1080u)]
    [DataRow(7u, 296228u, 1u)]
    [DataRow(7u, 296229u, 1u)]
    [DataRow(0u, uint.MaxValue, uint.MaxValue)]
    [DataRow(uint.MaxValue, 0u, uint.MaxValue)]
    [DataRow(uint.MaxValue, uint.MaxValue, 0u)]
    [DataRow(uint.MaxValue, uint.MaxValue, 1u)]
    [DataRow(65536u, 16777216u, 16777216u)]
    [DataRow(uint.MaxValue, uint.MaxValue, uint.MaxValue)]
    public void ThreeFactorsComparedAgainstArbitraryPrecision(uint n, uint a, uint b)
    {
        BigInteger budget = (BigInteger)n * a * b;
        bool accepted = budget >= 1920 * 1080;
        foreach (bool early in (ReadOnlySpan<bool>)[true, false])
        {
            var p = new DisplayProbe(false);
            var d = p.Display;
            d.AcceptChannel(1, data => p.Sent.Add(Layout.Decode(data)));
            d.OnOpen();
            if (early) d.QueueResize(1921, 1080, 150);
            d.OnDataReceived(DisplayProbe.Caps(n, a, b));
            if (!early) d.RequestResize(1921, 1080, 150, 1000);
            d.GetWaitTimeoutMs(2000);
            d.DrainPendingEventsOutsideLocks();
            Assert.AreEqual(budget > 0, d.IsReady);
            if (accepted)
            {
                Assert.AreEqual(new Layout(1920, 1080, 150), p.Sent.Single());
                Assert.IsEmpty(p.Errors);
            }
            else
            {
                Assert.IsEmpty(p.Sent);
                Assert.AreEqual(0x57u, p.Errors.Single());
                Assert.IsNull(d.GetDesktopState().Target);
                d.OnDataReceived(DisplayProbe.Caps());
                Assert.IsEmpty(p.Sent);
            }
        }
    }

    [TestMethod]
    [DataRow(int.MinValue, int.MinValue, 0u, 200, 200, 100u)]
    [DataRow(199, 201, 500u, 200, 201, 500u)]
    [DataRow(201, 200, 501u, 200, 200, 500u)]
    [DataRow(8191, 8192, 99u, 8190, 8192, 100u)]
    [DataRow(8192, 8192, 100u, 8192, 8192, 100u)]
    [DataRow(1921, 1081, 125u, 1920, 1081, 125u)]
    [DataRow(2560, 1440, 175u, 2560, 1440, 175u)]
    [DataRow(7680, 4320, 333u, 7680, 4320, 333u)]
    [DataRow(int.MaxValue, int.MaxValue, uint.MaxValue, 8192, 8192, 500u)]
    public void PhysicalMillimetresUseClippedValuesAndTruncateOnce(int width, int height, uint scale,
        int clippedWidth, int clippedHeight, uint clippedScale)
    {
        byte[] bytes = DispChannel.BuildMonitorLayoutPdu(width, height, scale);
        uint Field(int offset) => BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset));
        uint Millimetres(int pixels) => (uint)Math.Clamp(decimal.Floor(pixels * 25.4m * 100 / clippedScale / 96), 10m, 10000m);
        Assert.AreEqual(new Layout(clippedWidth, clippedHeight, clippedScale), Layout.Decode(bytes));
        Assert.AreEqual((uint)bytes.Length, Field(4));
        Assert.AreEqual(DispChannel.MonitorLayoutEntryBytes, Field(8));
        Assert.AreEqual(1u, Field(12));
        Assert.AreEqual(DispChannel.MonitorPrimary, Field(16));
        Assert.AreEqual(0u, Field(20) | Field(24) | Field(44));
        Assert.AreEqual((Millimetres(clippedWidth), Millimetres(clippedHeight)), (Field(36), Field(40)));
        Assert.AreEqual(100u, Field(52));
    }
}

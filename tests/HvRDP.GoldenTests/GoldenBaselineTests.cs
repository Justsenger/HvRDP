using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace HvRDP.GoldenTests;

[TestClass]
public sealed class GoldenBaselineTests
{
    [TestMethod]
    public void CaptureContainerBaseline_LoadsDeterministicDigest()
    {
        ReadOnlySpan<byte> sample = [0x10, 0x20, 0x30, 0xFF];
        byte[] sha = HvRDP.Protocol.HvRdpCaptureFormat.ComputeBgraSha256(sample);
        Assert.AreEqual(32, sha.Length);
    }
}

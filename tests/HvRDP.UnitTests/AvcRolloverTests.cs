using HvRDP.Channels;
using HvRDP.Graphics.D3D11;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace HvRDP.UnitTests;

[TestClass]
public sealed class AvcRolloverTests
{
    [TestMethod]
    public void ReplacementOnlyRetainsPreviouslyDecodedV2OnSameSurface()
    {
        const ushort v2 = RdpgfxCodecIds.Avc444V2;
        RdpgfxChannel.AvcRollover state = default;
        state.Confirm(true);
        Assert.IsFalse(state.Allows(0, v2));
        state.Decoded(0, v2);
        state.Confirm(false);
        Assert.IsFalse(state.Allows(0, v2));
        state.Decoded(7, v2);
        state.Confirm(true);
        Assert.IsTrue(state.Allows(7, v2));
        Assert.IsFalse(state.Allows(0, v2));
        Assert.IsFalse(state.Allows(7, RdpgfxCodecIds.Hevc420));
        Assert.IsFalse(state.Allows(7, RdpgfxCodecIds.Avc420));
        state.Decoded(7, v2);
        Assert.IsTrue(state.Allows(7, v2));
        state.Decoded(7, RdpgfxCodecIds.Planar);
        Assert.IsFalse(state.Allows(7, v2));
        state.Confirm(true);
        Assert.IsFalse(state.Allows(7, v2));
    }
}

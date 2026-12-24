using HvRDP.Channels;
using HvRDP.Graphics.D3D11;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace HvRDP.UnitTests;

[TestClass]
public sealed class AvcRolloverTests
{
    [TestMethod]
    public void MixedClearUpdatesDoNotCutOffTheRetainedV2Frame()
    {
        const ushort v2 = RdpgfxCodecIds.Avc444V2;
        RdpgfxChannel.AvcRollover state = default;
        state.Decoded(0, v2);
        state.Confirm(true);
        // 画质切换后的同一表面，第 97 至 102 帧为 V2，第 103 帧先收到两块 ClearCodec。
        for (int n = 97; n <= 102; n++)
        {
            state.BeginFrame();
            Assert.IsTrue(state.Allows(0, v2));
            state.Decoded(0, v2);
            state.EndFrame();
        }
        state.BeginFrame();
        state.Decoded(0, RdpgfxCodecIds.ClearCodec);
        state.Decoded(0, RdpgfxCodecIds.ClearCodec);
        Assert.IsTrue(state.Allows(0, v2));
        Assert.IsFalse(state.Allows(1, v2));
        Assert.IsFalse(state.Allows(0, RdpgfxCodecIds.Avc444));
        Assert.IsFalse(state.Allows(0, RdpgfxCodecIds.Hevc420));
        state.Decoded(0, v2);
        state.EndFrame();
        Assert.IsTrue(state.Allows(0, v2));
    }

    [TestMethod]
    public void AFrameWithOnlyClearUpdatesEndsV2Rollover()
    {
        const ushort v2 = RdpgfxCodecIds.Avc444V2;
        RdpgfxChannel.AvcRollover state = default;
        state.Decoded(7, v2);
        state.Confirm(true);
        state.BeginFrame();
        state.Decoded(7, RdpgfxCodecIds.ClearCodec);
        Assert.IsTrue(state.Allows(7, v2));
        state.EndFrame();
        Assert.IsFalse(state.Allows(7, v2));
        state.Confirm(true);
        Assert.IsFalse(state.Allows(7, v2));
    }

    [TestMethod]
    public void MixedUpdatesCannotExtendPermissionToOtherSurfacesOrFrameBoundaries()
    {
        const ushort v2 = RdpgfxCodecIds.Avc444V2;
        RdpgfxChannel.AvcRollover state = default;
        state.Decoded(7, v2);
        state.Confirm(true);
        state.Decoded(7, RdpgfxCodecIds.ClearCodec);
        Assert.IsFalse(state.Allows(7, v2));
        state.Decoded(7, v2);
        state.Confirm(true);
        state.BeginFrame();
        state.Decoded(6, RdpgfxCodecIds.ClearCodec);
        Assert.IsFalse(state.Allows(7, v2));
        Assert.IsFalse(state.Allows(6, v2));
        state.EndFrame();
        state.Decoded(7, v2);
        state.Confirm(true);
        state.BeginFrame();
        state.Decoded(7, RdpgfxCodecIds.ClearCodec);
        state.BeginFrame();
        Assert.IsFalse(state.Allows(7, v2));
        state.EndFrame();
    }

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

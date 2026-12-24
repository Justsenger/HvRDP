using HvRDP.Channels;
using HvRDP.Graphics.D3D11;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace HvRDP.UnitTests;

[TestClass]
public sealed class AvcRolloverTests
{
    [TestMethod]
    public void PartialUpdatesBeforeQualityConfirmationKeepOnlyTheSameVideoSurface()
    {
        const ushort v2 = RdpgfxCodecIds.Avc444V2;
        RdpgfxChannel.AvcRollover state = default;
        state.Created(0, 1280, 800, 0x21);
        state.Decoded(0, v2);
        // 17763 的第 102 至 107 帧仅更新左上角 44×32。确认后重建同一表面，第 109 帧继续 V2。
        for (int n = 0; n < 6; n++)
        {
            state.BeginFrame();
            state.Decoded(0, RdpgfxCodecIds.ClearCodec, new(0, 0, 44, 32));
            state.EndFrame();
        }
        Assert.IsFalse(state.Allows(0, v2));
        state.Confirm(true);
        state.Created(0, 1280, 800, 0x21);
        state.BeginFrame();
        Assert.IsTrue(state.Allows(0, v2));
        Assert.IsFalse(state.Allows(1, v2));
        Assert.IsFalse(state.Allows(0, RdpgfxCodecIds.Avc444));
        state.Decoded(0, v2);
        state.EndFrame();
        state.BeginFrame();
        state.Decoded(0, RdpgfxCodecIds.ClearCodec, new(0, 0, 1280, 800));
        state.EndFrame();
        Assert.IsFalse(state.Allows(0, v2));
    }

    [TestMethod]
    public void OnlyPartialRectanglesWithinTheCurrentSurfaceCanPreserveVideo()
    {
        const ushort v2 = RdpgfxCodecIds.Avc444V2;
        RdpgfxChannel.AvcRollover state = default;
        state.Created(3, 1280, 800, 0x21);
        state.Decoded(3, v2);
        state.Decoded(3, RdpgfxCodecIds.ClearCodec, new(1270, 0, 1290, 32));
        state.Confirm(true);
        Assert.IsFalse(state.Allows(3, v2));
        state.Decoded(3, v2);
        state.Decoded(4, RdpgfxCodecIds.ClearCodec, new(0, 0, 44, 32));
        state.Confirm(true);
        Assert.IsFalse(state.Allows(3, v2));
        state.Decoded(3, v2);
        state.Decoded(3, RdpgfxCodecIds.ClearCodec, new(1240, 0, 1280, 800));
        state.Confirm(true);
        Assert.IsTrue(state.Allows(3, v2));
        state.BeginFrame();
        state.Decoded(3, RdpgfxCodecIds.ClearCodec, new(0, 0, 1280, 800));
        state.Decoded(3, RdpgfxCodecIds.ClearCodec, new(0, 0, 44, 32));
        state.EndFrame();
        Assert.IsFalse(state.Allows(3, v2));
    }

    [TestMethod]
    public void PartialClearCannotStartOrReviveVideoAfterReplacement()
    {
        const ushort v2 = RdpgfxCodecIds.Avc444V2;
        RdpgfxChannel.AvcRollover state = default;
        state.Created(0, 1280, 800, 0x21);
        state.Decoded(0, RdpgfxCodecIds.ClearCodec, new(0, 0, 44, 32));
        state.Confirm(true);
        Assert.IsFalse(state.Allows(0, v2));
        state.Decoded(0, v2);
        state.Decoded(0, RdpgfxCodecIds.ClearCodec, new(0, 0, 1280, 800));
        state.Decoded(0, RdpgfxCodecIds.ClearCodec, new(0, 0, 44, 32));
        state.Confirm(true);
        Assert.IsFalse(state.Allows(0, v2));
        state.Decoded(0, v2);
        state.Confirm(true);
        state.Deleted(0);
        state.Created(0, 1280, 800, 0x21);
        Assert.IsFalse(state.Allows(0, v2));
        state.Decoded(0, v2);
        state.Confirm(true);
        state.Created(0, 1024, 768, 0x21);
        Assert.IsFalse(state.Allows(0, v2));
        state.Decoded(0, v2);
        state.Confirm(true);
        state.Created(0, 1024, 768, 0x20);
        Assert.IsFalse(state.Allows(0, v2));
    }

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

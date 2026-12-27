using HvRDP.Graphics;
using static System.Buffers.Binary.BinaryPrimitives;
using static HvRDP.Graphics.RdpgfxCapsFlags;
using static HvRDP.Graphics.RdpgfxCapVersions;
using static HvRDP.Graphics.RdpgfxCodecIds;
using static HvRDP.Tests.MultiplexingGfx.Check;
using static HvRDP.Tests.MultiplexingGfx.GfxPdu;

namespace HvRDP.Tests.MultiplexingGfx;

[TestClass]
public sealed class CapabilityTests
{
    // HvRDP's FrameRate offer has two mandatory echo bits. The 8.0 ThinClient hint is optional.
    [TestMethod]
    [DataRow(V80, 0u, false)]
    [DataRow(V81, SmallCache, false)]
    [DataRow(V100, 0u, true)]
    [DataRow(V101, 0u, false)]
    [DataRow(V102, 0u, true)]
    [DataRow(V103, AvcThinClient, true)]
    [DataRow(V104, AvcThinClient, true)]
    [DataRow(V105, AvcThinClient, true)]
    [DataRow(V106, AvcThinClient, true)]
    [DataRow(V106Compat, AvcThinClient, true)]
    [DataRow(V107, AvcThinClient, true)]
    [DataRow(V111, AvcThinClient, true)]
    [DataRow(V112, AvcThinClient, true)]
    [DataRow(V113, AvcThinClient, true)]
    [DataRow(V115, AvcThinClient, true)]
    public void MissingEchoBitsAndCorrectedConfirmation(uint version, uint required, bool qoe)
    {
        using var rig = new GraphicsRig();
        rig.OfferVideo(HvRdpQualityMode.FrameRate);
        if (required != 0)
        {
            Reject(() => rig.Receive(Confirmation(version, 0)));
            rig.Receive(Start(42), End(42));
            Assert.IsEmpty(rig.Sent);
            Assert.IsEmpty(rig.Updates);
        }
        rig.Confirm(version, required);
        Assert.HasCount(1, rig.Updates);
        Assert.AreEqual(version == V81, rig.Store.SmallCache);
        rig.Receive(Start(43), End(43));
        Assert.HasCount(qoe ? 2 : 1, rig.Sent);
        var ack = rig.Sent[0];
        Assert.AreEqual((ushort)0x0D, ReadUInt16LittleEndian(ack));
        Assert.AreEqual(43u, ReadUInt32LittleEndian(ack.AsSpan(12)));
        Assert.AreEqual(1u, ReadUInt32LittleEndian(ack.AsSpan(16)));
        if (qoe)
        {
            Assert.AreEqual((ushort)0x16, ReadUInt16LittleEndian(rig.Sent[1]));
            Assert.AreEqual(43u, ReadUInt32LittleEndian(rig.Sent[1].AsSpan(8)));
        }
    }

    [TestMethod]
    [DataRow(V81, AvcThinClient)]
    [DataRow(V103, SmallCache)]
    [DataRow(V115, HevcEnable)]
    public void UnrelatedBitCannotSubstituteForRequiredEcho(uint version, uint flags)
    {
        using var rig = new GraphicsRig();
        rig.OfferVideo(HvRdpQualityMode.FrameRate);
        Reject(() => rig.Receive(Confirmation(version, flags)));
        Assert.IsEmpty(rig.Updates);
    }

    [TestMethod]
    [DataRow(V101)]
    [DataRow(0u)]
    [DataRow(V115 + 1)]
    public void ConfirmationMustBelongToActualSoftwareOffer(uint version)
    {
        using var rig = new GraphicsRig();
        Reject(() => rig.Receive(Confirmation(version, 0)));
        rig.Receive(CreateSurface(1, 2, 2));
        Assert.IsNull(rig.Store.FindSurfaceLocked(1));
        Assert.IsEmpty(rig.Updates);
    }

    [TestMethod]
    [DataRow(-1)]
    [DataRow(1)]
    public void ConfirmDataLengthMustEqualRemainderOfThisPdu(int delta)
    {
        using var rig = new GraphicsRig();
        byte[] body = Confirmation(V115, AvcDisabled)[8..];
        Array.Resize(ref body, body.Length + delta);
        Reject(() => rig.Receive(Command(0x13, body)));
        Assert.IsEmpty(rig.Updates);
    }

    [TestMethod]
    public void NextPduCannotSupplyMissingCapabilityBytes()
    {
        using var rig = new GraphicsRig();
        byte[] truncated = Confirmation(V115, AvcDisabled)[8..^1];
        Reject(() => rig.Receive(Command(0x13, truncated), CreateSurface(1, 3, 4)));
        Assert.IsEmpty(rig.Updates);
        Assert.IsNull(rig.Store.FindSurfaceLocked(1));
    }

    // A minimal, structurally complete envelope passes the metadata parser in the positive controls.
    private static byte[] Video(ushort codec, uint version)
    {
        byte[] nal = [0, 0, 1, 0x65];
        byte[] payload = codec switch
        {
            Avc420 => [0, 0, 0, 0, .. nal],
            Avc444 or Avc444V2 => [8, 0, 0, 0x40, 0, 0, 0, 0, .. nal],
            Hevc420 when version >= V113 => [0, 0, 0, 0, 4, 0, 0, 0, 4, 0, 0, 0, 0, .. nal],
            Hevc420 => [0, 0, 0, 0, 4, 0, 0, 0, 4, 0, 0, 0, .. nal],
            _ => throw new ArgumentOutOfRangeException(nameof(codec))
        };
        return Wire(codec, 2, 2, payload);
    }

    [TestMethod]
    [DataRow(Avc420)]
    [DataRow(Avc444)]
    [DataRow(Avc444V2)]
    [DataRow(Hevc420)]
    public void SoftwareConfirmationRejectsVideoBeforeDecode(ushort codec)
    {
        using var rig = new GraphicsRig();
        rig.Confirm();
        var surface = rig.Create(1, 2, 2);
        Reject(() => rig.Receive(Video(codec, V115)));
        Assert.AreEqual(0u, rig.CodecMask);
        Assert.IsFalse(surface.HasContent);
    }

    [TestMethod]
    [DataRow(V80, 0u, Avc420)]
    [DataRow(V81, SmallCache, Avc420)]
    [DataRow(V100, AvcDisabled, Avc420)]
    [DataRow(V102, 0u, Avc444V2)]
    [DataRow(V103, AvcDisabled, Avc444V2)]
    [DataRow(V111, 0u, Hevc420)]
    [DataRow(V112, 0u, Hevc420)]
    [DataRow(V115, AvcDisabled | HevcEnable, Avc444)]
    public void VersionAndRemoteRestrictionsStillApplyWithVideoOffer(uint version, uint flags, ushort codec)
    {
        using var rig = new GraphicsRig();
        rig.OfferVideo(HvRdpQualityMode.Balanced);
        rig.Confirm(version, flags);
        Reject(() => rig.Receive(Video(codec, version)));
        Assert.AreEqual(0u, rig.CodecMask);
    }

    [TestMethod]
    [DataRow(V100, 0u, Avc420, RdpgfxObservedCodecBits.Avc420)]
    [DataRow(V101, 0u, Avc444, RdpgfxObservedCodecBits.Avc444)]
    [DataRow(V103, 0u, Avc444V2, RdpgfxObservedCodecBits.Avc444)]
    [DataRow(V112, HevcEnable, Hevc420, RdpgfxObservedCodecBits.Hevc420)]
    [DataRow(V113, HevcEnable, Hevc420, RdpgfxObservedCodecBits.Hevc420)]
    [DataRow(V115, HevcEnable, Hevc420, RdpgfxObservedCodecBits.Hevc420)]
    public void NegotiatedPacketReachesOnlyExpectedPipelineEntry(uint version, uint flags, ushort codec, uint bit)
    {
        using var rig = new GraphicsRig();
        rig.OfferVideo(HvRdpQualityMode.Balanced);
        rig.Confirm(version, flags);
        rig.Receive(Video(codec, version));
        Assert.AreEqual(bit, rig.CodecMask);
        Assert.IsFalse(rig.Pipeline.IsHardwareD3D11);
    }

    [TestMethod]
    public void CapsResetRemovesPriorVideoPermissionBeforeReconfirmation()
    {
        using var rig = new GraphicsRig();
        rig.OfferVideo(HvRdpQualityMode.Balanced);
        rig.Confirm(V115, HevcEnable);
        var hevc = Video(Hevc420, V115);
        rig.Receive(Command(0x1B), hevc);
        Assert.AreEqual(0u, rig.CodecMask);
        Assert.AreEqual((0u, false), rig.Updates[^1]);
        Assert.AreEqual((ushort)0x12, ReadUInt16LittleEndian(rig.Sent.Single()));
        rig.Confirm();
        Reject(() => rig.Receive(hevc));
        Assert.AreEqual(0u, rig.CodecMask);
    }
}

using System.Text;
using static HvRDP.Channels.CliprdrChannel;
using static HvRDP.HvRdpLimits;
using static HvRDP.Tests.ClipboardFiles.ClipboardPeer;

namespace HvRDP.Tests.ClipboardFiles;

[TestClass, DoNotParallelize]
public sealed class SnapshotBudgetTests
{
    [TestMethod]
    [DataRow(0)]
    [DataRow(MaxClipboardItemBytes + 1)]
    [DataRow(MaxClipboardSnapshotBytes + 1)]
    public void InvalidSingleLocalItemPreservesPreviousData(int length)
    {
        using var peer = new ClipboardPeer();
        Assert.IsTrue(peer.Clip.SetClipboard(new("keep")));
        peer.Ack();
        peer.Clear();
        Assert.IsFalse(peer.Clip.SetClipboard(new(PngBytes: new byte[length])));
        Assert.IsEmpty(peer.Types);
        peer.Request(CfUnicodeText);
        var response = peer.Sent(CbFormatDataResponse).Single();
        Assert.AreEqual(CbResponseOk, response.Flags);
        Assert.AreEqual("keep\0", Encoding.Unicode.GetString(response.Body));
    }

    [TestMethod]
    [DataRow(MaxClipboardItemBytes - 1, false, true)]
    [DataRow(MaxClipboardItemBytes, true, true)]
    [DataRow(MaxClipboardItemBytes, false, false)]
    public void HtmlTerminatorCountsAgainstTheSingleItemLimit(int length, bool terminated, bool accepted)
    {
        using var peer = new ClipboardPeer();
        byte[] html = new byte[length];
        html[^1] = terminated ? (byte)0 : (byte)65;
        Assert.AreEqual(accepted, peer.Clip.SetClipboard(new(HtmlBytes: html)));
        Assert.HasCount(accepted ? 1 : 0, peer.Sent(CbFormatList));
        if (accepted)
        {
            peer.Request(LocalFormatHtml);
            var response = peer.Sent(CbFormatDataResponse).Single();
            Assert.AreEqual(CbResponseOk, response.Flags);
            Assert.AreEqual(MaxClipboardItemBytes, response.Body.Length);
            Assert.AreEqual((byte)0, response.Body[^1]);
            Assert.IsTrue(response.Body[..length].SequenceEqual(html));
        }
    }

    [TestMethod]
    [DataRow(MaxClipboardItemBytes / 2 - 1, true)]
    [DataRow(MaxClipboardItemBytes / 2, false)]
    public void Utf16TextReservesTwoBytesForTermination(int charCount, bool accepted)
    {
        using var peer = new ClipboardPeer();
        Assert.AreEqual(accepted, peer.Clip.SetClipboard(new(new string('界', charCount))));
        if (accepted)
        {
            peer.Request(CfUnicodeText);
            var packet = peer.Sent(CbFormatDataResponse).Single();
            Assert.AreEqual(MaxClipboardItemBytes, packet.Body.Length);
            Assert.IsTrue(packet.Body[^4..].SequenceEqual(Encoding.Unicode.GetBytes("界\0")));
        }
        else
            Assert.IsEmpty(peer.Types);
    }

    [TestMethod]
    [DataRow("\0start")]
    [DataRow("a\0b")]
    [DataRow("end\0")]
    public void LocalTextCannotIncludeAnEmbeddedTerminator(string value)
    {
        using var peer = new ClipboardPeer();
        Assert.IsFalse(peer.Clip.SetClipboard(new(value)));
        Assert.IsEmpty(peer.Types);
    }

    [TestMethod]
    [DataRow(-1)]
    [DataRow(0)]
    [DataRow(1)]
    public void LocalSnapshotBudgetIncludesAppendedRtfNull(int delta)
    {
        using var peer = new ClipboardPeer();
        byte[] first = new byte[MaxClipboardItemBytes];
        int secondLength = MaxClipboardSnapshotBytes - first.Length - 2 + delta;
        byte[] second = new byte[secondLength];
        byte[] rtf = [0x52];
        Assert.AreEqual(delta <= 0, peer.Clip.SetClipboard(new(PngBytes: first, DibBytes: second, RtfBytes: rtf)));
        if (delta > 0)
        {
            Assert.IsEmpty(peer.Types);
            peer.Request(LocalFormatPng);
            Assert.AreEqual(CbResponseFail, peer.Sent(CbFormatDataResponse).Single().Flags);
            return;
        }

        peer.Request(LocalFormatRtf);
        var response = peer.Sent(CbFormatDataResponse).Single();
        Assert.AreEqual(CbResponseOk, response.Flags);
        CollectionAssert.AreEqual(new byte[] { 0x52, 0 }, response.Body.ToArray());
    }

    [TestMethod]
    [DataRow(MaxClipboardItemBytes + 1)]
    [DataRow(MaxClipboardSnapshotBytes + 1)]
    public void OversizedRemoteItemCannotBePublished(int size)
    {
        using var peer = new ClipboardPeer();
        peer.Offer((0xD011, "PNG"));
        var error = Assert.ThrowsExactly<HvRdpProtocolException>(() => peer.Data(new byte[size]));
        Assert.AreEqual(HvRdpErrorCode.QuotaExceeded, error.ErrorCode);
        peer.Drain();
        Assert.IsEmpty(peer.Snapshots);
    }

    [TestMethod]
    [DataRow(-1)]
    [DataRow(0)]
    [DataRow(1)]
    public void RemoteSnapshotBudgetCountsWireBytesBeforeHtmlTrimming(int delta)
    {
        using var peer = new ClipboardPeer();
        peer.Offer((0xD011, "PNG"), (CfDib, null), (0xD013, "HTML Format"));
        byte[] image = new byte[MaxClipboardItemBytes];
        image[0] = 0x89;
        int bitmapLength = MaxClipboardSnapshotBytes - image.Length - 2 + delta;
        Assert.AreEqual(0xD011u, peer.Sent(CbFormatDataRequest).Single().Word());
        peer.Data(image);
        Assert.AreEqual(CfDib, peer.Sent(CbFormatDataRequest)[1].Word());
        peer.Data(image.AsSpan(0, bitmapLength));
        peer.Drain();
        Assert.IsEmpty(peer.Snapshots);
        Assert.AreEqual(0xD013u, peer.Sent(CbFormatDataRequest)[2].Word());
        if (delta > 0)
        {
            var error = Assert.ThrowsExactly<HvRdpProtocolException>(() => peer.Data([65, 0]));
            Assert.AreEqual(HvRdpErrorCode.QuotaExceeded, error.ErrorCode);
            peer.Drain();
            Assert.IsEmpty(peer.Snapshots);
        }
        else
        {
            peer.Data([65, 0]);
            peer.Drain();
            var result = peer.Snapshots.Single();
            Assert.AreEqual(image.Length, result.PngBytes!.Value.Length);
            Assert.AreEqual(bitmapLength, result.DibBytes!.Value.Length);
            CollectionAssert.AreEqual(new byte[] { 65 }, result.HtmlBytes!.Value.ToArray());
        }

        peer.Offer((CfUnicodeText, null));
        peer.Data(Encoding.Unicode.GetBytes("reset\0"));
        peer.Drain();
        Assert.AreEqual(new HvRdpClipboardSnapshot("reset"), peer.Snapshots[^1]);
        Assert.HasCount(delta > 0 ? 1 : 2, peer.Snapshots);
    }

    [TestMethod]
    public void LocalPayloadIsCopiedAndKeepsBinaryTrailingZeroes()
    {
        using var peer = new ClipboardPeer();
        byte[] png = [137, 80, 78, 71, 0, 0];
        byte[] rtf = [82, 0];
        Assert.IsTrue(peer.Clip.SetClipboard(new(PngBytes: png, RtfBytes: rtf)));
        Array.Fill(png, (byte)255);
        Array.Fill(rtf, (byte)255);
        peer.Request(LocalFormatPng);
        peer.Request(LocalFormatRtf);
        var replies = peer.Sent(CbFormatDataResponse);
        CollectionAssert.AreEqual(new byte[] { 137, 80, 78, 71, 0, 0 }, replies[0].Body.ToArray());
        CollectionAssert.AreEqual(new byte[] { 82, 0 }, replies[1].Body.ToArray());
    }

    [TestMethod]
    [DataRow(CbResponseFail)]
    [DataRow((ushort)(CbResponseFail | CbResponseOk))]
    [DataRow((ushort)0)]
    public void UnsuccessfulSecondFormatLeavesOnlyFirstPayload(ushort flags)
    {
        using var peer = new ClipboardPeer();
        peer.Offer((CfUnicodeText, null), (CfDib, null));
        peer.Data(Encoding.Unicode.GetBytes("first\0"));
        peer.Drain();
        Assert.IsEmpty(peer.Snapshots);
        peer.Data([40, 0], flags);
        peer.Drain();
        Assert.AreEqual(new HvRdpClipboardSnapshot("first"), peer.Snapshots.Single());
    }
}

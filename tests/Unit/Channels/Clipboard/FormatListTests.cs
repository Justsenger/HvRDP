using System.Buffers.Binary;
using System.Text;
using static HvRDP.Channels.CliprdrChannel;
using static HvRDP.Tests.ClipboardFiles.ClipboardPeer;

namespace HvRDP.Tests.ClipboardFiles;

[TestClass]
public sealed class FormatListTests
{
    private static byte[] Short(uint id, string name, bool ascii = false)
    {
        byte[] slot = new byte[36];
        BinaryPrimitives.WriteUInt32LittleEndian(slot, id);
        (ascii ? Encoding.ASCII : Encoding.Unicode).GetBytes(name, slot.AsSpan(4));
        return slot;
    }

    [TestMethod]
    [DataRow(false, "图像", "图像")]
    [DataRow(false, "PNG\0ignored", "PNG")]
    [DataRow(true, "HTML Format\0tail", "HTML Format")]
    [DataRow(false, "0123456789ABCDEF", "0123456789ABCDEF")]
    [DataRow(true, "0123456789ABCDEF0123456789ABCDEF", "0123456789ABCDEF0123456789ABCDEF")]
    public void FixedWidthShortNameCannotConsumeNextId(bool ascii, string encoded, string expected)
    {
        ushort flags = ascii ? CbAsciiNames : (ushort)0;
        byte[] bytes = [.. Short(0xD081, encoded, ascii), .. Short(CfDib, "", ascii)];
        Assert.IsTrue(TryParseFormatList(bytes, flags, false, out var formats));
        Assert.HasCount(2, formats);
        Assert.AreEqual(0xD081u, formats[0].FormatId);
        Assert.AreEqual(expected, formats[0].Name);
        Assert.AreEqual(CfDib, formats[1].FormatId);
        Assert.IsNull(formats[1].Name);
    }

    [TestMethod]
    [DataRow(1)]
    [DataRow(2)]
    [DataRow(3)]
    [DataRow(35)]
    public void TruncatedShortRecordAfterAValidOneMustRejectEntireList(int remainder)
    {
        using var peer = new ClipboardPeer(Full & ~CbUseLongFormatNames);
        byte[] bytes = [.. Short(CfUnicodeText, ""), .. Short(0xD085, "HTML Format")[..remainder]];
        var error = Assert.ThrowsExactly<HvRdpProtocolException>(() => peer.Receive(CbFormatList, bytes));
        Assert.AreEqual(HvRdpErrorCode.ProtocolViolation, error.ErrorCode);
        Assert.IsEmpty(peer.Types);
        peer.Drain();
        Assert.IsEmpty(peer.Resets);
    }

    [TestMethod]
    [DataRow(1)]
    [DataRow(2)]
    [DataRow(3)]
    public void IncompleteNextIdAfterALongNameIsNotACompleteList(int tail)
    {
        using var peer = new ClipboardPeer();
        byte[] bytes = [.. LongList((CfUnicodeText, null)), .. BitConverter.GetBytes(CfDib)[..tail]];
        var error = Assert.ThrowsExactly<HvRdpProtocolException>(() => peer.Receive(CbFormatList, bytes));
        Assert.AreEqual(HvRdpErrorCode.ProtocolViolation, error.ErrorCode);
        Assert.IsEmpty(peer.Types);
    }

    [TestMethod]
    [DataRow(1)]
    [DataRow(2)]
    [DataRow(3)]
    [DataRow(8)]
    public void LongNameRequiresAnAlignedCompleteTerminator(int missing)
    {
        using var peer = new ClipboardPeer();
        byte[] valid = LongList((CfDib, null), (0xD081, "PNG"));
        byte[] bytes = valid[..^missing];
        Assert.IsFalse(TryParseFormatList(bytes, 0, true, out _));
        var error = Assert.ThrowsExactly<HvRdpProtocolException>(() => peer.Receive(CbFormatList, bytes));
        Assert.AreEqual(HvRdpErrorCode.ProtocolViolation, error.ErrorCode);
        Assert.IsEmpty(peer.Types);
        peer.Drain();
        Assert.IsEmpty(peer.Resets);
    }

    [TestMethod]
    public void LongNamesKeepUtf16CodeUnitsEvenWithAsciiShortNameFlag()
    {
        byte[] bytes = LongList((0xF001, "报告📁"), (CfDibV5, null), (0xF003, "Rich Text Format"));
        Assert.IsTrue(TryParseFormatList(bytes, CbAsciiNames, true, out var formats));
        Assert.HasCount(3, formats);
        Assert.AreEqual("报告📁", formats[0].Name);
        Assert.AreEqual(CfDibV5, formats[1].FormatId);
        Assert.IsNull(formats[1].Name);
        Assert.AreEqual("Rich Text Format", formats[2].Name);
        Assert.AreEqual(0xF003u, formats[2].FormatId);
    }

    [TestMethod]
    [DataRow(false, 1024, true)]
    [DataRow(false, 1025, false)]
    [DataRow(true, 1024, true)]
    [DataRow(true, 1025, false)]
    public void FormatCountBoundaryIsIndependentOfEncoding(bool longNames, int count, bool valid)
    {
        byte[] body = longNames
            ? LongList(Enumerable.Range(0, count).Select(i => ((uint)i, (string?)null)).ToArray())
            : Enumerable.Range(0, count).SelectMany(i => Short((uint)i, "")).ToArray();
        Assert.AreEqual(valid, TryParseFormatList(body, 0, longNames, out var formats));
        if (valid)
        {
            Assert.HasCount(count, formats);
            Assert.AreEqual((uint)(count - 1), formats[^1].FormatId);
        }
    }

    [TestMethod]
    [DataRow("PNG", 0xD091u)]
    [DataRow("html format", 0xD092u)]
    [DataRow("RICH TEXT FORMAT", 0xD093u)]
    [DataRow("filegroupdescriptorw", DescriptorId)]
    public void RegisteredFormatUsesItsAdvertisedIdOnce(string name, uint id)
    {
        using var peer = new ClipboardPeer();
        peer.Offer((0xDF00, "Other"), (id, name), (id, name));
        Assert.AreEqual(id, peer.Sent(CbFormatDataRequest).Single().Word());
        peer.Data([], CbResponseFail);
        peer.Drain();
        Assert.HasCount(1, peer.Sent(CbFormatDataRequest));
        Assert.IsEmpty(peer.Snapshots);
        Assert.IsEmpty(peer.Files);
    }

    [TestMethod]
    [DataRow(CfUnicodeText, "Unrelated")]
    [DataRow(CfDib, "Not DIB")]
    [DataRow(CfDibV5, "Other")]
    [DataRow(LocalFormatPng, null)]
    [DataRow(LocalFormatHtml, null)]
    [DataRow(LocalFormatRtf, null)]
    public void NumericAliasAloneCannotSelectADifferentFormat(uint id, string? name)
    {
        using var peer = new ClipboardPeer();
        peer.Offer((id, name));
        peer.Drain();
        CollectionAssert.AreEqual(new[] { CbFormatListResponse }, peer.Types);
        Assert.AreEqual(CbResponseOk, peer.Sent(CbFormatListResponse).Single().Flags);
        Assert.IsEmpty(peer.Snapshots);
    }

    [TestMethod]
    [DataRow(true, false)]
    [DataRow(false, true)]
    public void BothConsentAndFileCapabilityAreRequiredToRequestDescriptors(bool enabled, bool streaming)
    {
        using var peer = new ClipboardPeer(streaming ? Full : Full & ~CbStreamFileClipEnabled);
        peer.Clip.EnableRemoteFileLists = enabled;
        peer.Offer((DescriptorId, "FileGroupDescriptorW"), (CfUnicodeText, null));
        Assert.AreEqual(CfUnicodeText, peer.Sent(CbFormatDataRequest).Single().Word());
        peer.Data(Encoding.Unicode.GetBytes("ok\0"));
        peer.Drain();
        Assert.AreEqual("ok", peer.Snapshots.Single().Text);
        Assert.HasCount(1, peer.Sent(CbFormatDataRequest));
        Assert.IsEmpty(peer.Files);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task OutboundFileNamesAreCompleteAndTerminatedInBothModes(bool longNames)
    {
        using var peer = new ClipboardPeer(longNames ? Full : Full & ~CbUseLongFormatNames);
        var task = peer.Announce();
        var packet = peer.Sent(CbFormatList).Single();
        peer.Ack();
        Assert.IsTrue(await task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.AreEqual(longNames ? (ushort)0 : CbAsciiNames, packet.Flags);
        byte[] expected = longNames
            ? LongList((LocalFormatFileGroupDescriptorW, "FileGroupDescriptorW"), (LocalFormatFileContents, "FileContents"))
            : [.. Short(LocalFormatFileGroupDescriptorW, "FileGroupDescriptorW", true),
               .. Short(LocalFormatFileContents, "FileContents", true)];
        CollectionAssert.AreEqual(expected, packet.Body.ToArray());
    }

    [TestMethod]
    public void MixedShortNamesUseOneEncodingAcrossEntireList()
    {
        using var peer = new ClipboardPeer(Full & ~CbUseLongFormatNames);
        Assert.IsTrue(peer.Clip.SetClipboard(new("text", HtmlBytes: "html"u8.ToArray(), RtfBytes: "rtf"u8.ToArray())));
        var packet = peer.Sent(CbFormatList).Single();
        Assert.AreEqual(CbAsciiNames, packet.Flags);
        byte[] expected = [.. Short(CfUnicodeText, "", true), .. Short(LocalFormatHtml, "HTML Format", true),
            .. Short(LocalFormatRtf, "Rich Text Format", true)];
        CollectionAssert.AreEqual(expected, packet.Body.ToArray());
    }

    [TestMethod]
    public void ShuffledFormatsPublishOneSnapshotBeforeIndependentFileEvent()
    {
        using var peer = new ClipboardPeer();
        peer.Offer((DescriptorId, "FileGroupDescriptorW"), (0xD010, "Rich Text Format"), (CfDib, null),
            (0xD012, "PNG"), (0xD013, "HTML Format"), (CfUnicodeText, null), (CfDibV5, null));
        Dictionary<uint, byte[]> data = new()
        {
            [0xD012] = [137, 80, 0],
            [CfDibV5] = [124, 0],
            [CfUnicodeText] = Encoding.Unicode.GetBytes("text\0extra"),
            [CfDib] = [40, 0],
            [0xD013] = "html\0\0"u8.ToArray(),
            [0xD010] = "rtf\0"u8.ToArray()
        };
        for (int i = 0; i < 6; i++)
        {
            Assert.IsEmpty(peer.Snapshots);
            var requests = peer.Sent(CbFormatDataRequest);
            Assert.HasCount(i + 1, requests);
            Assert.IsTrue(data.Remove(requests[i].Word(), out var bytes));
            peer.Data(bytes);
            peer.Drain();
        }
        var snapshot = peer.Snapshots.Single();
        Assert.AreEqual("text", snapshot.Text);
        CollectionAssert.AreEqual(new byte[] { 137, 80, 0 }, snapshot.PngBytes!.Value.ToArray());
        CollectionAssert.AreEqual(new byte[] { 124, 0 }, snapshot.DibV5Bytes!.Value.ToArray());
        CollectionAssert.AreEqual(new byte[] { 40, 0 }, snapshot.DibBytes!.Value.ToArray());
        CollectionAssert.AreEqual("html"u8.ToArray(), snapshot.HtmlBytes!.Value.ToArray());
        CollectionAssert.AreEqual("rtf"u8.ToArray(), snapshot.RtfBytes!.Value.ToArray());
        Assert.IsEmpty(peer.Files);
        Assert.AreEqual(DescriptorId, peer.Sent(CbFormatDataRequest)[6].Word());
        peer.Data(SerializeFileGroupDescriptorW([Entry("a.txt")]));
        peer.Drain();
        Assert.HasCount(1, peer.Snapshots);
        Assert.AreEqual("a.txt", peer.Files.Single().Entries.Single().RelativePath);
    }
}

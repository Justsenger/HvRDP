using static HvRDP.Channels.CliprdrChannel;
using static HvRDP.Tests.ClipboardFiles.ClipboardPeer;

namespace HvRDP.Tests.ClipboardFiles;

[TestClass]
public sealed class PathNormalizationTests
{
    [TestMethod]
    [DataRow(null)]
    [DataRow("")]
    [DataRow("   ")]
    [DataRow(".")]
    [DataRow("..")]
    [DataRow(@"..\")]
    [DataRow("../")]
    [DataRow(@"..\file")]
    [DataRow("../file")]
    [DataRow(@"a\..\..\b")]
    [DataRow(@"a\../b")]
    [DataRow(@"a\.\b")]
    [DataRow("a//b")]
    [DataRow(@"folder\")]
    [DataRow(@"\root")]
    [DataRow("/root")]
    [DataRow(@"C:\a")]
    [DataRow("C:a")]
    [DataRow(@"\\server\share")]
    [DataRow("//server/share/file")]
    [DataRow(@"\\?\C:\a")]
    [DataRow(@"\\.\disk")]
    [DataRow("a.txt:Zone.Identifier")]
    [DataRow(@"dir\a.txt:stream:$DATA")]
    [DataRow("a ")]
    [DataRow("a.")]
    [DataRow(@"folder \a.txt")]
    [DataRow(@"folder.\a.txt")]
    [DataRow("a<b")]
    [DataRow("a>b")]
    [DataRow("a\"b")]
    [DataRow("a|b")]
    [DataRow("a?b")]
    [DataRow("a*b")]
    public void InvalidFilePathLeavesNoPartialOutput(string? path)
    {
        Assert.IsFalse(TryNormalizeSafeRelativePath(path, false, out string normalized));
        Assert.AreEqual(string.Empty, normalized);
    }

    [TestMethod]
    [DataRow("CON")]
    [DataRow("PRN")]
    [DataRow("AUX")]
    [DataRow("NUL")]
    [DataRow("COM1")]
    [DataRow("COM2")]
    [DataRow("COM3")]
    [DataRow("COM4")]
    [DataRow("COM5")]
    [DataRow("COM6")]
    [DataRow("COM7")]
    [DataRow("COM8")]
    [DataRow("COM9")]
    [DataRow("LPT1")]
    [DataRow("LPT2")]
    [DataRow("LPT3")]
    [DataRow("LPT4")]
    [DataRow("LPT5")]
    [DataRow("LPT6")]
    [DataRow("LPT7")]
    [DataRow("LPT8")]
    [DataRow("LPT9")]
    [DataRow("CONIN$")]
    [DataRow("CONOUT$")]
    [DataRow("conin$")]
    [DataRow("ConOut$")]
    [DataRow("NUL.txt")]
    [DataRow(@"dir\COM1.log")]
    [DataRow(@"dir\coNin$.txt")]
    [DataRow(@"ConOut$\part.bin")]
    [DataRow(@"a\lPt9.txt.gz")]
    [DataRow(@"a\pRn .log")]
    [DataRow(@"aux\child.txt")]
    [DataRow("COM\u00b9.txt")]
    [DataRow("LPT\u00b2")]
    [DataRow("com\u00b3")]
    public void DeviceSegmentRejectsTheWholeRemoteTree(string path)
    {
        using var peer = new ClipboardPeer();
        peer.FileData(SerializeFileGroupDescriptorW([Entry("ok.bin"), Entry(path), Entry("tail.bin")]));
        Assert.IsEmpty(peer.Files, $"Unexpected descriptor publication for '{path}'.");
        Assert.IsEmpty(peer.Sent(CbLockClipData));
        Assert.IsFalse(TryNormalizeSafeRelativePath(path, false, out _));
    }

    [TestMethod]
    [DataRow(0x00)]
    [DataRow(0x01)]
    [DataRow(0x02)]
    [DataRow(0x03)]
    [DataRow(0x04)]
    [DataRow(0x05)]
    [DataRow(0x06)]
    [DataRow(0x07)]
    [DataRow(0x08)]
    [DataRow(0x09)]
    [DataRow(0x0A)]
    [DataRow(0x0B)]
    [DataRow(0x0C)]
    [DataRow(0x0D)]
    [DataRow(0x0E)]
    [DataRow(0x0F)]
    [DataRow(0x10)]
    [DataRow(0x11)]
    [DataRow(0x12)]
    [DataRow(0x13)]
    [DataRow(0x14)]
    [DataRow(0x15)]
    [DataRow(0x16)]
    [DataRow(0x17)]
    [DataRow(0x18)]
    [DataRow(0x19)]
    [DataRow(0x1A)]
    [DataRow(0x1B)]
    [DataRow(0x1C)]
    [DataRow(0x1D)]
    [DataRow(0x1E)]
    [DataRow(0x1F)]
    public async Task LocalControlCodeIsRejectedBeforeSerialization(int code)
    {
        using var peer = new ClipboardPeer();
        string path = $"docs/item{(char)code}name.bin";
        Assert.IsFalse(TryNormalizeSafeRelativePath(path, false, out _));
        var pending = peer.Announce(path);
        peer.Ack();
        var error = await Throws<ArgumentException>(pending).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual("files", error.ParamName);
        Assert.IsEmpty(peer.Types);
    }

    [TestMethod]
    [DataRow("dir//")]
    [DataRow(@"dir\.\")]
    [DataRow("../")]
    [DataRow("/")]
    [DataRow("dir. /")]
    [DataRow(@"C:\")]
    [DataRow(@"a\NUL\")]
    public void DirectoryMarkerCannotHideAnInvalidSegment(string path)
    {
        Assert.IsFalse(TryNormalizeSafeRelativePath(path, true, out string normalized));
        Assert.AreEqual(string.Empty, normalized);
    }

    [TestMethod]
    [DataRow("COM0", false, "COM0")]
    [DataRow("LPT10.txt", false, "LPT10.txt")]
    [DataRow("CONSOLE", false, "CONSOLE")]
    [DataRow("NULx.dat", false, "NULx.dat")]
    [DataRow(".hidden", false, ".hidden")]
    [DataRow("a..b", false, "a..b")]
    [DataRow("a b/c .txt", false, @"a b\c .txt")]
    [DataRow("folder/sub/", true, @"folder\sub")]
    [DataRow(@"folder\sub\", true, @"folder\sub")]
    [DataRow("文档/📁/报告.txt", false, @"文档\📁\报告.txt")]
    public void ValidRelativeNamesSurviveNormalizationAndDescriptorParsing(string input, bool directory, string expected)
    {
        Assert.IsTrue(TryNormalizeSafeRelativePath(input, directory, out string normalized));
        Assert.AreEqual(expected, normalized);
        using var peer = new ClipboardPeer();
        peer.Remote(Entry(input, directory: directory));
        var received = peer.Files.Single().Entries.Single();
        Assert.AreEqual(expected, received.RelativePath);
        Assert.AreEqual(directory, received.IsDirectory);
    }

    [TestMethod]
    [DataRow(258, false, true)]
    [DataRow(259, false, true)]
    [DataRow(260, false, false)]
    [DataRow(259, true, true)]
    [DataRow(260, true, false)]
    public async Task NameBudgetCountsUtf16UnitsAfterDirectoryNormalization(int length, bool directory, bool valid)
    {
        using var peer = new ClipboardPeer();
        string normalized = "root\\" + new string('x', length - 7) + "📁";
        string input = normalized + (directory ? "/" : "");
        Assert.AreEqual(valid, TryNormalizeSafeRelativePath(input, directory, out string actual));
        Assert.AreEqual(valid ? normalized : string.Empty, actual);
        var task = peer.Clip.AnnounceFilesAsync([Entry(input, directory: directory)],
            (_, _, _, _, _) => Task.FromResult<byte[]?>(null));
        peer.Ack();
        if (valid)
        {
            Assert.IsTrue(await task.WaitAsync(TimeSpan.FromSeconds(5)));
            peer.Request(LocalFormatFileGroupDescriptorW);
            var descriptor = peer.Sent(CbFormatDataResponse).Single();
            string name = System.Text.Encoding.Unicode.GetString(descriptor.Body.Slice(76, 520));
            Assert.AreEqual(normalized, name.TrimEnd('\0'));
            Assert.AreEqual('\0', name[^1]);
        }
        else
        {
            await Throws<ArgumentException>(task).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.IsEmpty(peer.Types);
        }
    }
}

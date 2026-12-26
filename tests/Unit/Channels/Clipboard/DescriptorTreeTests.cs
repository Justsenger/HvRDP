using System.Buffers.Binary;
using System.Text;
using static HvRDP.Channels.CliprdrChannel;
using static HvRDP.HvRdpLimits;
using static HvRDP.Tests.ClipboardFiles.ClipboardPeer;

namespace HvRDP.Tests.ClipboardFiles;

[TestClass]
public sealed class DescriptorTreeTests
{
    [TestMethod]
    [DataRow("same.txt", "same.txt")]
    [DataRow(@"docs\report", @"DOCS\Report")]
    [DataRow("dir/a.bin", @"dir\a.bin")]
    public async Task LocalFilesCannotAnnounceTwoIndicesAtOneNormalizedPath(string first, string second)
    {
        using var peer = new ClipboardPeer();
        var pending = peer.Clip.AnnounceFilesAsync([Entry(first, 11), Entry(second, 22)],
            (_, _, _, _, _) => Task.FromResult<byte[]?>(null));
        peer.Ack();
        bool accepted;
        try
        {
            accepted = await pending.WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (ArgumentException error)
        {
            Assert.AreEqual("files", error.ParamName);
            accepted = false;
        }
        if (!accepted)
        {
            Assert.IsEmpty(peer.Types);
            Assert.IsFalse(peer.Clip.PasteCurrentFiles());
            return;
        }

        peer.Request(LocalFormatFileGroupDescriptorW);
        var descriptor = peer.Sent(CbFormatDataResponse).Single();
        Assert.AreEqual(CbResponseOk, descriptor.Flags);
        Assert.AreEqual(2u, descriptor.Word());
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < 2; ++i)
        {
            int start = 4 + i * FileDescriptorEntryBytes;
            Assert.AreEqual((uint)((i + 1) * 11), descriptor.Word(start + 68));
            string slot = Encoding.Unicode.GetString(descriptor.Body.Slice(start + 72, 520));
            string path = slot.Split('\0')[0];
            Assert.IsTrue(TryNormalizeSafeRelativePath(path, false, out string normalized));
            Assert.IsTrue(paths.Add(normalized), $"Duplicate local descriptor path '{normalized}'.");
        }
    }

    [TestMethod]
    [DataRow("same.txt", "same.txt", false)]
    [DataRow(@"docs\report", @"DOCS\Report", false)]
    [DataRow("dir/a.bin", @"dir\a.bin", false)]
    [DataRow("data/", "data", true)]
    public void CollidingPathsMustBeRejectedOrDisambiguated(string first, string second, bool firstDirectory)
    {
        using var peer = new ClipboardPeer();
        peer.FileData(SerializeFileGroupDescriptorW([Entry(first, 11, firstDirectory), Entry(second, 22)]));
        if (peer.Files.Count == 0)
        {
            Assert.IsEmpty(peer.Sent(CbLockClipData));
            return;
        }

        var entries = peer.Files.Single().Entries;
        Assert.HasCount(2, entries);
        Assert.AreEqual(2, entries.Select(e => e.RelativePath).Distinct(StringComparer.OrdinalIgnoreCase).Count(),
            "Two different descriptor indices resolve to the same normalized path.");
        Assert.AreEqual(firstDirectory, entries[0].IsDirectory);
        Assert.AreEqual(22L, entries[1].FileSize);
    }

    [TestMethod]
    public async Task SameBaseNamesInSeparateDirectoriesKeepTheirOwnIndicesAndSizes()
    {
        using var peer = new ClipboardPeer();
        uint epoch = peer.Remote(Entry("a/", directory: true), Entry("a/x.bin", 12),
            Entry("b/", directory: true), Entry(@"b\x.bin", FiveGiB + 12));
        var entries = peer.Files.Single().Entries;
        CollectionAssert.AreEqual(new[] { "a", @"a\x.bin", "b", @"b\x.bin" },
            entries.Select(e => e.RelativePath).ToArray());
        Assert.AreEqual(12L, entries[1].FileSize);
        Assert.AreEqual(FiveGiB + 12, entries[3].FileSize);
        var a = peer.Clip.ReadRemoteFileRangeAsync(epoch, 1, 0, 1);
        var b = peer.Clip.ReadRemoteFileRangeAsync(epoch, 3, FiveGiB, 1);
        var requests = peer.Sent(CbFileContentsRequest);
        Assert.HasCount(2, requests);
        Assert.AreEqual(1u, requests[0].Word(4));
        Assert.AreEqual(3u, requests[1].Word(4));
        peer.Reply(requests[1].Word(), [2]);
        peer.Reply(requests[0].Word(), [1]);
        CollectionAssert.AreEqual(new byte[] { 1 }, await a.WaitAsync(TimeSpan.FromSeconds(5)));
        CollectionAssert.AreEqual(new byte[] { 2 }, await b.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [TestMethod]
    [DataRow(0L)]
    [DataRow(4294967295L)]
    [DataRow(4294967296L)]
    [DataRow(FiveGiB + 37)]
    [DataRow(long.MaxValue)]
    public void FileSizeUsesHighWordThenLowWordInADescriptor(long size)
    {
        byte[] body = SerializeFileGroupDescriptorW([Entry("f", size)]);
        Assert.AreEqual(4 + FileDescriptorEntryBytes, body.Length);
        Assert.AreEqual(1u, BinaryPrimitives.ReadUInt32LittleEndian(body));
        Assert.AreEqual(FdFileSize, BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(4)) & FdFileSize);
        Assert.AreEqual((uint)(size >> 32), BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(68)));
        Assert.AreEqual((uint)size, BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(72)));
        using var peer = new ClipboardPeer();
        peer.FileData(body);
        Assert.AreEqual(size, peer.Files.Single().Entries.Single().FileSize);
    }

    [TestMethod]
    public void DirectoryOverridesConflictingFileMetadata()
    {
        var time = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);
        var dir = new HvRdpFileDescriptor("folder", true, 20L, time, 1);
        var file = new HvRdpFileDescriptor("folder/item", false, null, null, FileAttributeDirectory | 1);
        using var peer = new ClipboardPeer();
        peer.Remote(dir, file);
        var result = peer.Files.Single().Entries;
        Assert.AreEqual(dir with { FileSize = null, FileAttributes = FileAttributeDirectory | 1 }, result[0]);
        Assert.AreEqual(file with { RelativePath = @"folder\item", FileAttributes = 1 }, result[1]);
    }

    [TestMethod]
    [DataRow(0, 0u)]
    [DataRow(3, 0u)]
    [DataRow(4, 0u)]
    [DataRow(4 + FileDescriptorEntryBytes - 1, 1u)]
    [DataRow(4 + FileDescriptorEntryBytes, 2u)]
    [DataRow(4, uint.MaxValue)]
    public void IncompleteOrEmptyDescriptorIsNeverPublished(int length, uint declaredCount)
    {
        using var peer = new ClipboardPeer();
        var body = SerializeFileGroupDescriptorW([Entry("valid")])[..length];
        if (length >= 4)
            BinaryPrimitives.WriteUInt32LittleEndian(body, declaredCount);
        peer.FileData(body);
        Assert.IsEmpty(peer.Files);
        Assert.IsEmpty(peer.Sent(CbLockClipData));
        Assert.AreEqual(Timeout.Infinite, peer.Tick(ulong.MaxValue));
    }

    [TestMethod]
    [DataRow(MaxFileDescriptorEntries)]
    [DataRow(MaxFileDescriptorEntries + 1)]
    public void CountBoundaryUsesCompleteDistinctEntries(int count)
    {
        using var peer = new ClipboardPeer();
        var files = Enumerable.Range(0, count).Select(i => Entry($"data/{i}.bin", i)).ToArray();
        peer.FileData(SerializeFileGroupDescriptorW(files));
        if (count > MaxFileDescriptorEntries)
        {
            Assert.IsEmpty(peer.Files);
            Assert.IsEmpty(peer.Sent(CbLockClipData));
            return;
        }
        var received = peer.Files.Single().Entries;
        Assert.HasCount(count, received);
        for (int i = 0; i < count; ++i)
        {
            Assert.AreEqual($@"data\{i}.bin", received[i].RelativePath);
            Assert.AreEqual((long)i, received[i].FileSize);
        }
    }

    [TestMethod]
    public void FullNameFieldWithoutTerminatorDoesNotBecomeATruncatedFile()
    {
        using var peer = new ClipboardPeer();
        var body = SerializeFileGroupDescriptorW([Entry("placeholder")]);
        Encoding.Unicode.GetBytes(new string('t', 260), body.AsSpan(76, 520));
        peer.FileData(body);
        Assert.IsEmpty(peer.Files);
        Assert.IsEmpty(peer.Sent(CbLockClipData));
    }

    [TestMethod]
    public void UnsignedDescriptorSizeAboveInt64RejectsTheList()
    {
        using var peer = new ClipboardPeer();
        var body = SerializeFileGroupDescriptorW([Entry("file", 0)]);
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(68), 0x80000000u);
        peer.FileData(body);
        Assert.IsEmpty(peer.Files);
        Assert.IsEmpty(peer.Sent(CbLockClipData));
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(MaxFileDescriptorEntries + 1)]
    public async Task LocalCountLimitIsCheckedBeforeAnnouncement(int count)
    {
        using var peer = new ClipboardPeer();
        var entries = Enumerable.Range(0, count).Select(i => Entry($"{i}.txt")).ToArray();
        var pending = peer.Clip.AnnounceFilesAsync(entries, (_, _, _, _, _) => Task.FromResult<byte[]?>(null));
        var error = await Throws<ArgumentOutOfRangeException>(pending).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual("files", error.ParamName);
        Assert.IsEmpty(peer.Types);
    }

    [TestMethod]
    public async Task InvalidLocalSizeDoesNotReplaceAnAcknowledgedSelection()
    {
        using var peer = new ClipboardPeer();
        var first = peer.Announce("initial");
        peer.Ack();
        Assert.IsTrue(await first.WaitAsync(TimeSpan.FromSeconds(5)));
        var invalid = peer.Clip.AnnounceFilesAsync([Entry("bad", -1)], (_, _, _, _, _) => Task.FromResult<byte[]?>(null));
        await Throws<ArgumentOutOfRangeException>(invalid).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.HasCount(1, peer.Sent(CbFormatList));
        Assert.IsTrue(peer.Clip.PasteCurrentFiles());
        peer.Request(LocalFormatFileGroupDescriptorW);
        CollectionAssert.AreEqual(SerializeFileGroupDescriptorW([Entry("initial", 1)]),
            peer.Sent(CbFormatDataResponse).Single().Body.ToArray());
    }
}

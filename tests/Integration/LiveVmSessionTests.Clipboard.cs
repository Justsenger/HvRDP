using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using HvRDP.Channels;

namespace HvRDP.Tests;

public sealed partial class LiveVmSessionTests
{
    [TestMethod]
    public async Task Track06_ClipboardZeroInitFirstPacket2MiBTextHtml15BurstAndBidirectionalStreamingFiles()
    {
        var clientWireChunks = new List<byte[]>();
        StaticChannelMux? clientMux = null;
        clientMux = new StaticChannelMux((_, rawChunk) => clientWireChunks.Add(rawChunk));

        int pasteTriggered = 0;
        var clip = new CliprdrChannel(
            clientMux,
            () => { },
            () => { pasteTriggered++; return true; },
            initialEnableRemoteFileLists: true);

        clientMux.Register(clip);
        clientMux.BindServerChannelIds([1004]);

        var receivedSnaps = new List<HvRdpClipboardSnapshot>();
        HvRdpRemoteFileList? receivedFiles = null;
        clip.ClipboardReceived += s => receivedSnaps.Add(s);
        clip.FilesReceived += f => receivedFiles = f;

        // Helper to reassemble 1600-byte chunked StaticChannelMux writes from client -> server
        static List<byte[]> ReassembleCompletePdus(List<byte[]> rawChunks)
        {
            var result = new List<byte[]>();
            byte[]? buf = null;
            int pos = 0;
            foreach (byte[] pkt in rawChunks)
            {
                uint total = BinaryPrimitives.ReadUInt32LittleEndian(pkt.AsSpan(0, 4));
                uint flags = BinaryPrimitives.ReadUInt32LittleEndian(pkt.AsSpan(4, 4));
                ReadOnlySpan<byte> body = pkt.AsSpan(8);
                if ((flags & StaticChannelMux.ChannelFlagFirst) != 0)
                {
                    buf = new byte[total];
                    pos = 0;
                }
                body.CopyTo(buf.AsSpan(pos));
                pos += body.Length;
                if ((flags & StaticChannelMux.ChannelFlagLast) != 0 && buf is not null)
                {
                    result.Add(buf);
                    buf = null;
                }
            }
            return result;
        }

        void FeedServerPduFragmented(byte[] completeServerPdu)
        {
            // Fragment server -> client PDU across 1600-byte StaticChannelMux chunks just like real MCS traffic!
            int offset = 0;
            bool first = true;
            do
            {
                int take = Math.Min(StaticChannelMux.ChannelChunkLength, completeServerPdu.Length - offset);
                bool last = offset + take >= completeServerPdu.Length;
                uint flags = CliprdrChannel.CbResponseOk == 0 ? 0u : 0u;
                if (first) flags |= StaticChannelMux.ChannelFlagFirst;
                if (last) flags |= StaticChannelMux.ChannelFlagLast;
                flags |= StaticChannelMux.ChannelFlagShowProtocol;

                byte[] mcsChunk = new byte[8 + take];
                BinaryPrimitives.WriteUInt32LittleEndian(mcsChunk.AsSpan(0, 4), (uint)completeServerPdu.Length);
                BinaryPrimitives.WriteUInt32LittleEndian(mcsChunk.AsSpan(4, 4), flags);
                completeServerPdu.AsSpan(offset, take).CopyTo(mcsChunk.AsSpan(8));
                _ = clientMux!.TryProcessChannelData(1004, mcsChunk, securityLayer: null);

                offset += take;
                first = false;
            }
            while (offset < completeServerPdu.Length);
        }

        // The virtual machine can copy data before the host has set any clipboard content.
        byte[] serverCapsBody = new byte[16];
        BinaryPrimitives.WriteUInt16LittleEndian(serverCapsBody.AsSpan(0, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(serverCapsBody.AsSpan(4, 2), CliprdrChannel.CbCapsTypeGeneral);
        BinaryPrimitives.WriteUInt16LittleEndian(serverCapsBody.AsSpan(6, 2), 12);
        BinaryPrimitives.WriteUInt32LittleEndian(serverCapsBody.AsSpan(8, 4), 2u);
        BinaryPrimitives.WriteUInt32LittleEndian(
            serverCapsBody.AsSpan(12, 4),
            CliprdrChannel.CbUseLongFormatNames | CliprdrChannel.CbStreamFileClipEnabled | CliprdrChannel.CbHugeFileSupportEnabled);

        FeedServerPduFragmented(CliprdrChannel.BuildPacket(CliprdrChannel.CbClipCaps, 0, serverCapsBody));
        FeedServerPduFragmented(CliprdrChannel.BuildPacket(CliprdrChannel.CbMonitorReady, 0, []));

        List<byte[]> initPdus = ReassembleCompletePdus(clientWireChunks);
        Assert.AreEqual(2, initPdus.Count);
        Assert.AreEqual(CliprdrChannel.CbFormatList, BinaryPrimitives.ReadUInt16LittleEndian(initPdus[1].AsSpan(0, 2)));
        Assert.AreEqual(0u, BinaryPrimitives.ReadUInt32LittleEndian(initPdus[1].AsSpan(4, 4)), "Zero-init CB_FORMAT_LIST must be 0-byte empty list!");

        // First clipboard announcement from the virtual machine.
        FeedServerPduFragmented(BuildLongFormatListPdu((CliprdrChannel.CfUnicodeText, null)));
        FeedServerPduFragmented(CliprdrChannel.BuildPacket(CliprdrChannel.CbFormatDataResponse, CliprdrChannel.CbResponseOk, Encoding.Unicode.GetBytes("FirstGuestCopy\0")));
        clip.DrainPendingEventsOutsideLocks();
        Assert.AreEqual(1, receivedSnaps.Count);
        Assert.AreEqual("FirstGuestCopy", receivedSnaps[0].Text);

        // 2. 2 MiB large text (1,048,576 UTF-16 chars = 2,097,152 UTF-16LE bytes!) fragmented across 1,311+ MCS chunks -> 100% SHA-256 parity!
        var sb = new StringBuilder(1_048_576);
        for (int i = 0; i < 65_536; i++)
            sb.Append($"{i:X8}-HvRDP64");
        string large2MiBText = sb.ToString();
        Assert.AreEqual(1_048_576, large2MiBText.Length);
        byte[] expectedSha = SHA256.HashData(Encoding.UTF8.GetBytes(large2MiBText));

        // Receive 2 MiB of text from the virtual machine.
        FeedServerPduFragmented(BuildLongFormatListPdu((CliprdrChannel.CfUnicodeText, null)));
        FeedServerPduFragmented(CliprdrChannel.BuildPacket(CliprdrChannel.CbFormatDataResponse, CliprdrChannel.CbResponseOk, Encoding.Unicode.GetBytes(large2MiBText + "\0")));
        clip.DrainPendingEventsOutsideLocks();
        Assert.AreEqual(2, receivedSnaps.Count);
        CollectionAssert.AreEqual(expectedSha, SHA256.HashData(Encoding.UTF8.GetBytes(receivedSnaps[1].Text!)));

        // 3. Multi-format (Text + HTML Format + DIB) + 15-shot rapid burst coalescing (<= 2 wire CB_FORMAT_LIST PDUs!)
        clientWireChunks.Clear();
        byte[] sampleHtml = Encoding.UTF8.GetBytes("Version:1.0\r\n<html><body><b>HvRDP</b></body></html>");
        byte[] sampleDib = new byte[44];
        BinaryPrimitives.WriteInt32LittleEndian(sampleDib.AsSpan(0, 4), 40);
        BinaryPrimitives.WriteInt32LittleEndian(sampleDib.AsSpan(4, 4), 1);
        BinaryPrimitives.WriteInt32LittleEndian(sampleDib.AsSpan(8, 4), 1);
        BinaryPrimitives.WriteInt16LittleEndian(sampleDib.AsSpan(12, 2), 1);
        BinaryPrimitives.WriteInt16LittleEndian(sampleDib.AsSpan(14, 2), 32);

        for (int b = 0; b < 14; b++)
            Assert.IsTrue(clip.SetClipboard(new HvRdpClipboardSnapshot(Text: $"Coalesce-{b}")));
        Assert.IsTrue(clip.SetClipboard(new HvRdpClipboardSnapshot(Text: large2MiBText, DibBytes: sampleDib, HtmlBytes: sampleHtml)));

        // Server ACKs the first list -> client emits the single coalesced 15th list!
        FeedServerPduFragmented(CliprdrChannel.BuildPacket(CliprdrChannel.CbFormatListResponse, CliprdrChannel.CbResponseOk, []));
        FeedServerPduFragmented(CliprdrChannel.BuildPacket(CliprdrChannel.CbFormatListResponse, CliprdrChannel.CbResponseOk, []));

        List<byte[]> burstPdus = ReassembleCompletePdus(clientWireChunks);
        Assert.AreEqual(2, burstPdus.Count, "15 rapid SetClipboard calls must coalesce into at most 2 wire CB_FORMAT_LIST PDUs!");

        // The virtual machine requests 2 MiB of text, HTML and DIB data from the host.
        clientWireChunks.Clear();
        Span<byte> req4 = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(req4, CliprdrChannel.CfUnicodeText);
        FeedServerPduFragmented(CliprdrChannel.BuildPacket(CliprdrChannel.CbFormatDataRequest, 0, req4));
        BinaryPrimitives.WriteUInt32LittleEndian(req4, CliprdrChannel.LocalFormatHtml);
        FeedServerPduFragmented(CliprdrChannel.BuildPacket(CliprdrChannel.CbFormatDataRequest, 0, req4));
        BinaryPrimitives.WriteUInt32LittleEndian(req4, CliprdrChannel.CfDib);
        FeedServerPduFragmented(CliprdrChannel.BuildPacket(CliprdrChannel.CbFormatDataRequest, 0, req4));

        List<byte[]> dataReplies = ReassembleCompletePdus(clientWireChunks);
        Assert.AreEqual(3, dataReplies.Count);
        string hostToGuest2MiB = Encoding.Unicode.GetString(dataReplies[0].AsSpan(8, dataReplies[0].Length - 10));
        CollectionAssert.AreEqual(expectedSha, SHA256.HashData(Encoding.UTF8.GetBytes(hostToGuest2MiB)));

        // 4. Bidirectional 64-bit streaming files (1 MiB chunked transfer + PasteCurrentFiles Ctrl+V)
        byte[] fileContent = new byte[1024 * 1024 + 12345];
        new Random(0xF11E).NextBytes(fileContent);
        byte[] fileSha = SHA256.HashData(fileContent);

        Task<bool> announceTask = clip.AnnounceFilesAsync(
            [new HvRdpFileDescriptor(@"artifacts\payload.bin", false, fileContent.Length, DateTimeOffset.UtcNow, 0)],
            (idx, querySize, off, count, _) =>
            {
                if (idx != 0) return Task.FromResult<byte[]?>(null);
                if (querySize)
                {
                    byte[] sz = new byte[8];
                    BinaryPrimitives.WriteUInt64LittleEndian(sz, (ulong)fileContent.Length);
                    return Task.FromResult<byte[]?>(sz);
                }
                int take = (int)Math.Min(count, fileContent.LongLength - off);
                return Task.FromResult<byte[]?>(fileContent.AsSpan((int)off, take).ToArray());
            });
        FeedServerPduFragmented(CliprdrChannel.BuildPacket(CliprdrChannel.CbFormatListResponse, CliprdrChannel.CbResponseOk, []));
        Assert.IsTrue(await announceTask);
        Assert.IsTrue(clip.PasteCurrentFiles());
        Assert.AreEqual(1, pasteTriggered);

        // Download two chunks from the virtual machine (1 MiB and 12,345 bytes).
        FeedServerPduFragmented(BuildLongFormatListPdu((0xC088u, "FileGroupDescriptorW"), (0xC089u, "FileContents")));
        byte[] remoteFgd = CliprdrChannel.SerializeFileGroupDescriptorW(
            [new HvRdpFileDescriptor(@"exports\guest.bin", false, fileContent.Length, DateTimeOffset.UtcNow, 0)]);
        FeedServerPduFragmented(CliprdrChannel.BuildPacket(CliprdrChannel.CbFormatDataResponse, CliprdrChannel.CbResponseOk, remoteFgd));
        clip.DrainPendingEventsOutsideLocks();
        Assert.IsNotNull(receivedFiles);
        uint epoch = receivedFiles.Value.Epoch;

        using var downloaded = new MemoryStream();
        int rem = fileContent.Length;
        long cursorOff = 0;
        while (rem > 0)
        {
            int ask = Math.Min(HvRdpLimits.MaxFileChunkBytes, rem);
            clientWireChunks.Clear();
            Task<byte[]> chunkTask = clip.ReadRemoteFileRangeAsync(epoch, 0, cursorOff, ask);
            List<byte[]> reqPdus = ReassembleCompletePdus(clientWireChunks);
            uint sid = BinaryPrimitives.ReadUInt32LittleEndian(reqPdus[^1].AsSpan(8, 4));

            byte[] respBody = new byte[4 + ask];
            BinaryPrimitives.WriteUInt32LittleEndian(respBody.AsSpan(0, 4), sid);
            fileContent.AsSpan((int)cursorOff, ask).CopyTo(respBody.AsSpan(4));
            FeedServerPduFragmented(CliprdrChannel.BuildPacket(CliprdrChannel.CbFileContentsResponse, CliprdrChannel.CbResponseOk, respBody));

            byte[] chunk = await chunkTask;
            downloaded.Write(chunk);
            cursorOff += chunk.Length;
            rem -= chunk.Length;
        }

        CollectionAssert.AreEqual(fileSha, SHA256.HashData(downloaded.ToArray()));
    }
}

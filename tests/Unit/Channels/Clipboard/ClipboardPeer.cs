using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text;
using HvRDP.Channels;
using static HvRDP.Channels.CliprdrChannel;

namespace HvRDP.Tests.ClipboardFiles;

// Capture complete clipboard messages, including those above the mux chunk size.
internal sealed record Packet(byte[] Bytes)
{
    internal ushort Type => BinaryPrimitives.ReadUInt16LittleEndian(Bytes);
    internal ushort Flags => BinaryPrimitives.ReadUInt16LittleEndian(Bytes.AsSpan(2));
    internal ReadOnlySpan<byte> Body => Bytes.AsSpan(8);
    internal uint Word(int offset = 0) => BinaryPrimitives.ReadUInt32LittleEndian(Body[offset..]);
}

internal sealed class ClipboardPeer : IDisposable
{
    internal const uint Full = CbUseLongFormatNames | CbStreamFileClipEnabled | CbCanLockClipData | CbHugeFileSupportEnabled;
    internal const uint DescriptorId = 0xD071;
    internal const long FiveGiB = 5L << 30;
    private readonly StaticChannelMux _mux;
    private readonly ConcurrentQueue<Packet> _sent = new();

    internal CliprdrChannel Clip { get; }
    internal List<HvRdpClipboardSnapshot> Snapshots { get; } = [];
    internal List<HvRdpRemoteFileList> Files { get; } = [];
    internal List<uint> Resets { get; } = [];
    internal List<bool> Availability { get; } = [];
    internal int Pastes { get; private set; }
    internal int ReadyCount { get; private set; }
    internal bool PasteResult { get; set; } = true;
    internal Action<Packet>? OnSend { get; set; }

    internal ClipboardPeer(uint flags = Full, bool ready = true)
    {
        _mux = new StaticChannelMux((_, chunk) => Capture(chunk[8..]),
            enqueueWhole: (_, bytes, _) => Capture(bytes));
        Clip = new CliprdrChannel(_mux, () => { }, () => { Pastes++; return PasteResult; },
            initialEnableRemoteFileLists: true, onMonitorReady: () => ReadyCount++);
        Clip.AvailabilityChanged += Availability.Add;
        Clip.ClipboardReceived += Snapshots.Add;
        Clip.FilesReceived += Files.Add;
        Clip.RemoteClipboardReset += Resets.Add;
        _mux.Register(Clip);
        Connect(flags, ready);
    }

    internal void Connect(uint flags = Full, bool ready = true)
    {
        _mux.BindServerChannelIds([1004]);
        byte[] caps = new byte[16];
        BinaryPrimitives.WriteUInt16LittleEndian(caps, 1);
        BinaryPrimitives.WriteUInt16LittleEndian(caps.AsSpan(4), CbCapsTypeGeneral);
        BinaryPrimitives.WriteUInt16LittleEndian(caps.AsSpan(6), 12);
        BinaryPrimitives.WriteUInt32LittleEndian(caps.AsSpan(8), CbCapsVersion2);
        BinaryPrimitives.WriteUInt32LittleEndian(caps.AsSpan(12), flags);
        Receive(CbClipCaps, caps);
        if (ready)
        {
            Receive(CbMonitorReady);
            Drain();
            Clear();
        }
    }

    public void Dispose() => _mux.DisconnectAll();

    private void Capture(byte[] bytes)
    {
        var packet = new Packet(bytes);
        _sent.Enqueue(packet);
        OnSend?.Invoke(packet);
    }

    internal Packet[] Sent(ushort type) => _sent.Where(p => p.Type == type).ToArray();
    internal ushort[] Types => _sent.Select(p => p.Type).ToArray();
    internal void Clear() => _sent.Clear();
    internal void Drain() => Clip.DrainPendingEventsOutsideLocks();

    internal void Receive(ushort type, ReadOnlySpan<byte> body = default, ushort flags = 0)
        => Clip.OnDataReceived(BuildPacket(type, flags, body));

    internal void Ack(ushort flags = CbResponseOk) => Receive(CbFormatListResponse, flags: flags);
    internal void Data(ReadOnlySpan<byte> bytes, ushort flags = CbResponseOk) => Receive(CbFormatDataResponse, bytes, flags);
    internal void Request(uint id) => Receive(CbFormatDataRequest, BitConverter.GetBytes(id));
    internal void Control(ushort type, uint id) => Receive(type, BitConverter.GetBytes(id));

    internal static byte[] LongList(params (uint Id, string? Name)[] entries)
    {
        using var data = new MemoryStream();
        using var writer = new BinaryWriter(data);
        foreach (var (id, name) in entries)
        {
            writer.Write(id);
            writer.Write(Encoding.Unicode.GetBytes(name + "\0"));
        }
        return data.ToArray();
    }

    internal void Offer(params (uint Id, string? Name)[] entries) => Receive(CbFormatList, LongList(entries));

    internal void FileData(byte[] descriptor)
    {
        int requests = Sent(CbFormatDataRequest).Length;
        Offer((DescriptorId, "FileGroupDescriptorW"));
        var sent = Sent(CbFormatDataRequest);
        Assert.HasCount(requests + 1, sent);
        Assert.AreEqual(DescriptorId, sent[^1].Word());
        Data(descriptor);
        Drain();
    }

    internal static HvRdpFileDescriptor Entry(string path = "stream.bin", long? size = null, bool directory = false)
        => new(path, directory, size, null, 0);

    internal uint Remote(params HvRdpFileDescriptor[] entries)
    {
        int before = Files.Count;
        FileData(SerializeFileGroupDescriptorW(entries.Length == 0 ? [Entry()] : entries));
        Assert.HasCount(before + 1, Files);
        Assert.AreNotEqual(0u, Files[^1].Epoch);
        return Files[^1].Epoch;
    }

    internal Task<bool> Announce(string name = "local.bin", CancellationToken token = default)
        => Clip.AnnounceFilesAsync([Entry(name, 1)], (_, _, _, _, _) => Task.FromResult<byte[]?>([42]), token);

    internal async Task PublishAsync(HvRdpLocalFileReadCallback callback, params HvRdpFileDescriptor[] entries)
    {
        var pending = Clip.AnnounceFilesAsync(entries.Length == 0 ? [Entry()] : entries, callback);
        Ack();
        Assert.IsTrue(await pending.WaitAsync(TimeSpan.FromSeconds(5)));
        Clear();
    }

    internal void Reply(uint streamId, ReadOnlySpan<byte> bytes, ushort flags = CbResponseOk)
        => Receive(CbFileContentsResponse, [.. BitConverter.GetBytes(streamId), .. bytes], flags);

    internal void ReadLocal(uint streamId, uint kind = FileContentsRange, ulong offset = 0,
        uint count = 1, uint index = 0, uint? lockId = null)
    {
        byte[] body = new byte[lockId.HasValue ? 28 : 24];
        BinaryPrimitives.WriteUInt32LittleEndian(body, streamId);
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(4), index);
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(8), kind);
        BinaryPrimitives.WriteUInt64LittleEndian(body.AsSpan(12), offset);
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(20), count);
        if (lockId is uint id)
            BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(24), id);
        Receive(CbFileContentsRequest, body);
    }

    internal void CheckReply(uint streamId, ushort status, params byte[] payload)
    {
        var response = Sent(CbFileContentsResponse).Single(p => p.Word() == streamId);
        Assert.AreEqual(status, response.Flags);
        Assert.AreEqual((uint)(4 + payload.Length), BinaryPrimitives.ReadUInt32LittleEndian(response.Bytes.AsSpan(4)));
        CollectionAssert.AreEqual(payload, response.Body[4..].ToArray());
    }

    internal static Task<T> Throws<T>(Task operation) where T : Exception
        => Assert.ThrowsAsync<T>(() => operation.WaitAsync(TimeSpan.FromSeconds(5)));

    // Read the exact clock origins without mutating the channel or sleeping.
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_remoteRequestSentAtMs")]
    private static extern ref ulong RemoteSentAt(CliprdrChannel channel);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_listAckSentAtMs")]
    private static extern ref ulong ListSentAt(CliprdrChannel channel);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_queuedFileDeadline")]
    private static extern ref ulong FileDeadline(CliprdrChannel channel);

    internal ulong RemoteStart => RemoteSentAt(Clip);
    internal ulong ListStart => ListSentAt(Clip);
    internal ulong QueuedDeadline => FileDeadline(Clip);
    internal int Tick(ulong now) => Clip.CheckTimeoutsAndGetWaitMs(now);
}

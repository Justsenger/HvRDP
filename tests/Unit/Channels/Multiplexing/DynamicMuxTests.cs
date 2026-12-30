using System.Text;
using HvRDP.Channels;
using HvRDP.Graphics;
using static System.Buffers.Binary.BinaryPrimitives;
using static HvRDP.Tests.MultiplexingGfx.Check;

namespace HvRDP.Tests.MultiplexingGfx;

[TestClass]
public sealed class DynamicMuxTests
{
    private sealed class Endpoint : IDynamicChannelInstance
    {
        public int OpenCount { get; private set; }
        public int CloseCount { get; private set; }
        public List<byte[]> Messages { get; } = [];
        public void OnOpen() => OpenCount++;
        public void OnClose() => CloseCount++;
        public void OnDataReceived(ReadOnlySpan<byte> data) => Messages.Add(data.ToArray());
    }

    private class Listener(string name) : IDynamicChannelListener
    {
        public string ChannelName => name;
        public Dictionary<uint, Endpoint> Opened { get; } = [];
        public IDynamicChannelInstance AcceptChannel(uint id, Action<ReadOnlySpan<byte>> send) =>
            Opened[id] = new Endpoint();
    }

    private sealed class SharedListener() : Listener("shared"), ISingleInstanceChannel;

    private readonly Listener _a = new("one");
    private readonly Listener _b = new("two");
    private readonly List<byte[]> _sent = [];
    private readonly DrdynvcMux _mux;
    private readonly StaticChannelMux _outer;

    public DynamicMuxTests()
    {
        _outer = new((id, packet) =>
        {
            Assert.AreEqual((ushort)4, id);
            Assert.AreEqual(packet.Length - 8, ReadInt32LittleEndian(packet));
            Assert.AreEqual(3u, ReadUInt32LittleEndian(packet.AsSpan(4)));
            _sent.Add(packet[8..]);
        });
        _mux = new(_outer);
        _mux.RegisterListener(_a);
        _mux.RegisterListener(_b);
        _outer.Register(_mux);
        _outer.BindServerChannelIds([4]);
    }

    [TestMethod]
    public void OuterDictionaryIsLazyAndMixedSegmentsKeepOneHistoryPerChannel()
    {
        var a = Open(1);
        _ = Open(2, listener: _b);
        var channels = GpuMemory.Inspect.Read<System.Collections.IDictionary>(_mux, "_channels");
        ZgfxDecompressor? Decoder(uint id) => GpuMemory.Inspect.Read<ZgfxDecompressor?>(channels[id]!, "_decompressor");
        Send(0x30, 1, 42);
        Assert.IsNull(Decoder(1));
        var data = ZgfxBits.Multi(9, ZgfxBits.Raw([1, 2]), ZgfxBits.Literals([3]), ZgfxBits.Match(3, 6));
        Send([0x70, 1, .. data]);
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3, 1, 2, 3, 1, 2, 3 }, a.Messages[^1]);
        var dictionary = Decoder(1);
        Assert.IsNotNull(dictionary);
        Send([0x70, 1, .. ZgfxBits.Match(3, 3)]);
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, a.Messages[^1]);
        Assert.AreSame(dictionary, Decoder(1));
        Assert.IsNull(Decoder(2));
    }

    private void Send(params byte[] pdu) => _mux.OnDataReceived(pdu);

    private static byte[] Field(uint value, int code)
    {
        byte[] bytes = new byte[4];
        WriteUInt32LittleEndian(bytes, value);
        return bytes[..(code == 0 ? 1 : code == 1 ? 2 : 4)];
    }

    private Endpoint Open(uint id, int cb = 0, Listener? listener = null)
    {
        listener ??= _a;
        byte[] prefix = [(byte)(0x10 | cb), .. Field(id, cb)];
        Send([.. prefix, .. Encoding.ASCII.GetBytes(listener.ChannelName), 0]);
        CollectionAssert.AreEqual((byte[])[.. prefix, 0, 0, 0, 0], _sent[^1]);
        var endpoint = listener.Opened[id];
        Assert.AreEqual(1, endpoint.OpenCount);
        return endpoint;
    }

    [TestMethod]
    [DataRow(0, 0)]
    [DataRow(0, 1)]
    [DataRow(0, 2)]
    [DataRow(0, 3)]
    [DataRow(1, 0)]
    [DataRow(1, 1)]
    [DataRow(1, 2)]
    [DataRow(1, 3)]
    [DataRow(2, 0)]
    [DataRow(2, 1)]
    [DataRow(2, 2)]
    [DataRow(2, 3)]
    [DataRow(3, 0)]
    [DataRow(3, 1)]
    [DataRow(3, 2)]
    [DataRow(3, 3)]
    public void DataFirstWidthsPreserveIdAndTotal(int cb, int sp)
    {
        uint id = cb switch { 0 => 255, 1 => 0xFE01, _ => 0xFE012345 };
        int total = sp switch { 0 => 255, 1 => 256, _ => 65536 };
        var endpoint = Open(id, Math.Min(2, cb));
        byte[] payload = Pattern(total);
        byte[] first = [(byte)(0x20 | (sp << 2) | cb), .. Field(id, cb), .. Field((uint)total, sp), payload[0]];
        if (cb == 3 || sp == 3)
        {
            Reject(() => Send(first));
            Assert.IsEmpty(endpoint.Messages);
            return;
        }
        Send(first);
        for (int i = 1; i < total; i += 1024)
        {
            Assert.IsEmpty(endpoint.Messages);
            Send([(byte)(0x30 | cb), .. Field(id, cb), .. payload[i..Math.Min(i + 1024, total)]]);
        }
        CollectionAssert.AreEqual(payload, endpoint.Messages.Single());
    }

    [TestMethod]
    [DataRow(0x20, 1)]
    [DataRow(0x21, 1)]
    [DataRow(0x22, 3)]
    [DataRow(0x24, 2)]
    [DataRow(0x28, 4)]
    [DataRow(0x31, 1)]
    [DataRow(0x42, 3)]
    [DataRow(0x13, 4)]
    public void IncompleteOrReservedFieldsCannotRoute(int header, int available)
    {
        var endpoint = Open(1);
        byte[] packet = new byte[1 + available];
        packet[0] = (byte)header;
        packet[1] = 1;
        Reject(() => Send(packet));
        Assert.AreEqual(0, endpoint.CloseCount);
        Assert.IsEmpty(endpoint.Messages);
    }

    [TestMethod]
    [DataRow(1, 4, 1)]
    [DataRow(2, 12, 2)]
    [DataRow(3, 12, 3)]
    [DataRow(4, 12, 3)]
    [DataRow(65535, 12, 3)]
    public void CapabilityResponseSelectsCommonVersion(int version, int size, int expected)
    {
        var packet = new byte[size];
        packet[0] = 0x50;
        WriteUInt16LittleEndian(packet.AsSpan(2), (ushort)version);
        Send(packet);
        Open(1);
        Assert.HasCount(2, _sent);
        CollectionAssert.AreEqual(new byte[] { 0x50, 0, (byte)expected, 0 }, _sent[0]);
    }

    [TestMethod]
    [DataRow(0, 4)]
    [DataRow(1, 3)]
    [DataRow(2, 4)]
    [DataRow(3, 11)]
    public void IncompleteCapsReceiveNoReply(int version, int size)
    {
        var packet = new byte[size];
        packet[0] = 0x50;
        packet[2] = (byte)version;
        Reject(() => Send(packet));
        Assert.IsEmpty(_sent);
    }

    [TestMethod]
    public void ImplicitCapsOncePerConnectionAndSoftSyncPreservesData()
    {
        var first = Open(1);
        Open(2);
        Assert.HasCount(3, _sent);
        CollectionAssert.AreEqual(new byte[] { 0x50, 0, 3, 0 }, _sent[0]);
        Send(0x20, 1, 2, 7);
        Send(0x80, 0, 0, 0, 0, 0);
        CollectionAssert.AreEqual(new byte[] { 0x90, 0, 0, 0, 0, 0 }, _sent[^1]);
        Send(0x30, 1, 8);
        CollectionAssert.AreEqual(new byte[] { 7, 8 }, first.Messages.Single());
        _outer.DisconnectAll();
        Assert.AreEqual(1, first.CloseCount);
        _sent.Clear();
        _mux.SendDynamicData(1, [1]);
        Assert.IsEmpty(_sent);
        _outer.BindServerChannelIds([4]);
        Open(1);
        Assert.HasCount(2, _sent);
        CollectionAssert.AreEqual(new byte[] { 0x50, 0, 3, 0 }, _sent[0]);
    }

    [TestMethod]
    [DataRow(0, true)]
    [DataRow(1, true)]
    [DataRow(2, true)]
    [DataRow(0, false)]
    public void RebindingOneInterleavedIdRetiresOnlyItsOldMessage(int cb, bool close)
    {
        var old = Open(7, cb);
        var peer = Open(8);
        Send(0x20, 7, 3, 0xA1);
        Send(0x20, 8, 3, 0xB1);
        Send(0x30, 7, 0xA2);
        if (close)
        {
            byte[] request = [(byte)(0x40 | cb), .. Field(7, cb)];
            Send(request);
            CollectionAssert.AreEqual(request, _sent[^1]);
        }
        var fresh = Open(7, cb, _b);
        Send(0x30, 7, 0xC1);
        Send(0x30, 8, 0xB2, 0xB3);
        Assert.AreEqual(1, old.CloseCount);
        Assert.IsEmpty(old.Messages);
        Assert.AreEqual(0, peer.CloseCount);
        CollectionAssert.AreEqual(new byte[] { 0xC1 }, fresh.Messages.Single());
        CollectionAssert.AreEqual(new byte[] { 0xB1, 0xB2, 0xB3 }, peer.Messages.Single());
    }

    [TestMethod]
    public void LateCloseOfRetiredSingleInstanceIdIsHarmless()
    {
        var shared = new SharedListener();
        _mux.RegisterListener(shared);
        var old = Open(4, 0, shared);
        Send(0x20, 4, 2, 7);
        var current = Open(5, 0, shared);
        Send(0x40, 4);
        Send(0x30, 4, 8);
        Send(0x30, 5, 9);
        Assert.AreEqual(1, old.CloseCount);
        Assert.IsEmpty(old.Messages);
        Assert.AreEqual(0, current.CloseCount);
        CollectionAssert.AreEqual(new byte[] { 9 }, current.Messages.Single());
    }

    [TestMethod]
    public void CompressedChannelsMaintainIndependentHistoryAcrossReopen()
    {
        var old = Open(1);
        var peer = Open(2);
        Send(0x60, 1, 4, 0xE0, 0, 0x77);
        Send(0x60, 2, 4, 0xE0, 0, 0x33);
        Send(0x40, 1);
        var next = Open(1, 0, _b);
        byte[] repeat = ZgfxBits.Match(1, 3);
        Reject(() => Send([0x70, 1, .. repeat]), HvRdpErrorCode.CodecError);
        Send([0x70, 2, .. repeat]);
        Assert.IsEmpty(old.Messages);
        Assert.IsEmpty(next.Messages);
        CollectionAssert.AreEqual(new byte[] { 0x33, 0x33, 0x33, 0x33 }, peer.Messages.Single());
    }

    [TestMethod]
    [DataRow(255u, 0, 1598)]
    [DataRow(256u, 1, 1597)]
    [DataRow(65535u, 1, 1597)]
    [DataRow(65536u, 2, 1595)]
    [DataRow(uint.MaxValue, 2, 1595)]
    public void SendTransitionsFromOnePacketToTwoAtEncodedIdBoundary(uint id, int cb, int max)
    {
        var endpoint = Open(id, cb);
        _sent.Clear();
        var bytes = Pattern(max + 1);
        _mux.SendDynamicData(id, bytes.AsSpan(0, max));
        Assert.AreEqual(1600, _sent.Single().Length);
        Assert.AreEqual((byte)(0x30 | cb), _sent[0][0]);
        _mux.SendDynamicData(id, bytes);
        Assert.HasCount(3, _sent);
        Assert.AreEqual((byte)(0x24 | cb), _sent[1][0]);
        Assert.AreEqual((byte)(0x30 | cb), _sent[2][0]);
        foreach (var p in _sent) Send(p);
        Assert.HasCount(2, endpoint.Messages);
        CollectionAssert.AreEqual(bytes[..max], endpoint.Messages[0]);
        CollectionAssert.AreEqual(bytes, endpoint.Messages[1]);
    }

    [TestMethod]
    [DataRow(65535, 0x24)]
    [DataRow(65536, 0x28)]
    public void OutboundTotalWidthAndFinalOffsetRoundTrip(int size, int header)
    {
        var endpoint = Open(1);
        byte[] bytes = Pattern(size);
        var packets = DrdynvcMux.Fragment(1, bytes).ToArray();
        Assert.AreEqual((byte)header, packets[0][0]);
        foreach (byte[] packet in packets)
        {
            Assert.IsLessThanOrEqualTo(1600, packet.Length);
            Send(packet);
        }
        CollectionAssert.AreEqual(bytes, endpoint.Messages.Single());
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void OversizedFragmentDoesNotDeliverPartialData(bool first)
    {
        var sink = Open(1);
        if (!first) Send(0x20, 1, 2, 1);
        Reject(() => Send(first ? [0x20, 1, 1, 1, 2] : [0x30, 1, 2, 3]));
        Assert.IsEmpty(sink.Messages);
    }

    [TestMethod, DoNotParallelize]
    public void FirstAtQuotaCompletesWithExactLength()
    {
        const int limit = HvRdpLimits.MaxDvcReassemblyBytes;
        var sink = Open(1);
        Send([0x28, 1, .. Field(limit, 2), 0x51]);
        byte[] packet = new byte[1026];
        packet[0] = 0x30;
        packet[1] = 1;
        for (int i = 1; i < limit - 1024; i += 1024) Send(packet);
        Assert.IsEmpty(sink.Messages);
        packet[^2] = 0x52;
        Send(packet[..^1]);
        var data = sink.Messages.Single();
        Assert.AreEqual(limit, data.Length);
        Assert.AreEqual((byte)0x51, data[0]);
        Assert.AreEqual((byte)0x52, data[^1]);
        Assert.IsFalse(data.AsSpan(1, limit - 2).ContainsAnyExcept((byte)0));
    }

    [TestMethod]
    [DataRow(67108865u)]
    [DataRow(uint.MaxValue)]
    public void TotalAboveQuotaIsNotTruncated(uint total)
    {
        var endpoint = Open(1);
        Reject(() => Send([0x28, 1, .. Field(total, 2)]), HvRdpErrorCode.QuotaExceeded);
        Assert.IsEmpty(endpoint.Messages);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void CloseOrCompleteReleasesExactlyOneConcurrentSlot(bool close)
    {
        for (byte i = 1; i <= 18; i++) Open(i);
        for (byte i = 1; i <= 16; i++) Send(0x20, i, 2, i);
        Send(0x20, 1, 2, 0x7F);
        Reject(() => Send(0x20, 17, 2, 1), HvRdpErrorCode.QuotaExceeded);
        if (close) Send(0x40, 1);
        else
        {
            Send(0x30, 1, 9);
            CollectionAssert.AreEqual(new byte[] { 0x7F, 9 }, _a.Opened[1].Messages.Single());
        }
        Send(0x20, 17, 2, 7);
        Reject(() => Send(0x20, 18, 2, 1), HvRdpErrorCode.QuotaExceeded);
        Send(0x30, 17, 8);
        CollectionAssert.AreEqual(new byte[] { 7, 8 }, _a.Opened[17].Messages.Single());
    }

    [TestMethod]
    public void RejectedFirstDoesNotReserveAnIncompleteMessageSlot()
    {
        var refused = Open(1);
        Reject(() => Send(0x20, 1, 1, 7, 8));
        Assert.IsEmpty(refused.Messages);

        const int last = 1 + HvRdpLimits.MaxConcurrentDvcReassemblies;
        for (byte i = 2; i <= last; i++)
        {
            Open(i);
            Send(0x20, i, 2, i);
        }
        for (byte i = 2; i <= last; i++)
        {
            Send(0x30, i, 19);
            CollectionAssert.AreEqual(new byte[] { i, 19 }, _a.Opened[i].Messages.Single());
        }
    }

    [TestMethod]
    [DataRow(1)]
    [DataRow(4)]
    [DataRow(1599)]
    public void StaticSplitWithinDynamicFirstKeepsOneGraphicsFrame(int split)
    {
        using var rig = new GraphicsRig();
        _mux.RegisterListener(rig.Owner);
        var peer = Open(1);
        Send([0x10, 2, .. Encoding.ASCII.GetBytes(rig.Owner.ChannelName), 0]);
        Assert.AreEqual((ushort)0x12, ReadUInt16LittleEndian(_sent[^1].AsSpan(2)));
        _sent.Clear();
        byte[] pixels = Pattern(32 * 16 * 4);
        for (int i = 3; i < pixels.Length; i += 4) pixels[i] = 255;
        byte[] gfx = [.. GfxPdu.Confirmation(RdpgfxCapVersions.V115, RdpgfxCapsFlags.AvcDisabled),
            .. GfxPdu.CreateSurface(1, 32, 16), .. GfxPdu.Start(17), .. GfxPdu.ScaledOutput(0, 0, 32, 16),
            .. GfxPdu.Wire(RdpgfxCodecIds.Uncompressed, 32, 16, pixels), .. GfxPdu.End(17)];
        var fragments = DrdynvcMux.Fragment(2, ZgfxBits.Raw(gfx)).ToArray();
        Assert.HasCount(2, fragments);
        var first = fragments[0];
        void Outer(uint flags, ReadOnlySpan<byte> part)
        {
            byte[] packet = new byte[8 + part.Length];
            WriteInt32LittleEndian(packet, first.Length);
            WriteUInt32LittleEndian(packet.AsSpan(4), flags);
            part.CopyTo(packet.AsSpan(8));
            Assert.IsTrue(_outer.TryProcessChannelData(4, packet, null));
        }
        Outer(StaticChannelMux.ChannelFlagFirst, first.AsSpan(0, split));
        Assert.IsEmpty(rig.Updates);
        Outer(StaticChannelMux.ChannelFlagLast, first.AsSpan(split));
        Send(0x30, 1, 42);
        CollectionAssert.AreEqual(new byte[] { 42 }, peer.Messages.Single());
        Assert.IsEmpty(rig.Updates);
        Assert.IsEmpty(_sent);
        Assert.IsTrue(_outer.TryProcessChannelData(4, StaticChannelMux.MakeChunk(fragments[1], 0, false), null));
        Assert.AreEqual((RdpgfxCapVersions.V115, true), rig.Updates.Single());
        Assert.HasCount(2, _sent);
        Assert.IsTrue(_sent[0].AsSpan(0, 4).SequenceEqual((byte[])[0x30, 2, 0x0D, 0]));
        Assert.IsTrue(_sent[1].AsSpan(0, 4).SequenceEqual((byte[])[0x30, 2, 0x16, 0]));
        using var frame = rig.Compositor.ProduceNextFrame();
        Assert.IsNotNull(frame);
        Assert.AreEqual((32, 16), (frame.Width, frame.Height));
        for (int y = 0; y < 16; y++)
            Assert.IsTrue(frame.Pixels.Slice(y * frame.Stride, 128).SequenceEqual(pixels.AsSpan(y * 128, 128)));
        _outer.DisconnectAll();
        Assert.IsFalse(rig.Store.HasMappedSurface);
    }
}

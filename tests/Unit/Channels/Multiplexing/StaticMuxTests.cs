using HvRDP.Channels;
using HvRDP.Protocol;
using static System.Buffers.Binary.BinaryPrimitives;
using static HvRDP.Channels.StaticChannelMux;
using static HvRDP.Tests.MultiplexingGfx.Check;

namespace HvRDP.Tests.MultiplexingGfx;

[TestClass]
public sealed class StaticMuxTests
{
    private const uint Both = ChannelFlagFirst | ChannelFlagLast;
    private const uint Limit = HvRdpLimits.MaxDvcReassemblyBytes;

    private sealed class Sink(string name, bool show = false) : IStaticChannelHandler
    {
        public string Name => name;
        public uint Options => show ? GccConference.ChannelOptionShowProtocol : 0;
        public List<byte[]> Messages { get; } = [];
        public ushort Id { get; private set; }
        public void OnConnected(ushort channelId) => Id = channelId;
        public void OnDisconnected() => Id = 0;
        public void OnDataReceived(ReadOnlySpan<byte> data) => Messages.Add(data.ToArray());
    }

    private readonly Sink _a = new("a");
    private readonly Sink _b = new("b", true);
    private readonly List<(ushort Id, byte[] Data)> _sent = [];
    private readonly StaticChannelMux _mux;

    public StaticMuxTests()
    {
        _mux = new((id, data) => _sent.Add((id, data)));
        _mux.Register(_a);
        _mux.Register(_b);
        _mux.BindServerChannelIds([4, 5]);
    }

    private static byte[] Chunk(uint total, uint flags, params byte[] bytes)
    {
        byte[] chunk = new byte[8 + bytes.Length];
        WriteUInt32LittleEndian(chunk, total);
        WriteUInt32LittleEndian(chunk.AsSpan(4), flags);
        bytes.CopyTo(chunk, 8);
        return chunk;
    }

    private void Receive(uint total, uint flags, params byte[] bytes) =>
        Assert.IsTrue(_mux.TryProcessChannelData(4, Chunk(total, flags, bytes), null));

    [TestMethod]
    [DataRow(0)]
    [DataRow(4)]
    [DataRow(7)]
    public void HeaderMustIncludeBothWords(int size)
    {
        Reject(() => _mux.TryProcessChannelData(4, new byte[size], null));
        Assert.IsEmpty(_a.Messages);
    }

    [TestMethod]
    [DataRow(0u)]
    [DataRow(ChannelFlagLast)]
    [DataRow(ChannelFlagLast | ChannelFlagShowProtocol)]
    public void OrphanFragmentCannotStartAssembly(uint flags)
    {
        Reject(() => Receive(1, flags, 4));
        Assert.IsEmpty(_a.Messages);
        Receive(1, Both, 6);
        CollectionAssert.AreEqual(new byte[] { 6 }, _a.Messages.Single());
    }

    [TestMethod]
    [DataRow(0, 3)]
    [DataRow(1, 3)]
    [DataRow(2, 2)]
    public void LastRequiresExactCumulativeLength(int finalBytes, int total)
    {
        Receive((uint)total, ChannelFlagFirst, 1);
        Reject(() => Receive((uint)total, ChannelFlagLast, new byte[finalBytes]));
        Assert.IsEmpty(_a.Messages);
    }

    [TestMethod]
    public void FirstCannotExceedItsOwnDeclaredLength()
    {
        Reject(() => Receive(1, ChannelFlagFirst, 1, 2));
        Assert.IsEmpty(_a.Messages);
    }

    [TestMethod]
    public void FullBufferStillWaitsForLast()
    {
        Receive(2, ChannelFlagFirst, 1);
        Receive(2, 0, 2);
        Assert.IsEmpty(_a.Messages);
        Receive(2, ChannelFlagLast);
        Reject(() => Receive(2, ChannelFlagLast));
        CollectionAssert.AreEqual(new byte[] { 1, 2 }, _a.Messages.Single());
    }

    [TestMethod]
    public void MiddleCannotExceedRemainingCapacity()
    {
        Receive(2, ChannelFlagFirst, 1);
        Reject(() => Receive(2, 0, 2, 3));
        Assert.IsEmpty(_a.Messages);
    }

    [TestMethod]
    public void ShortSingleIsRejected()
    {
        Reject(() => Receive(2, Both, 1));
        Assert.IsEmpty(_a.Messages);
    }

    [TestMethod]
    public void SingleStripsPaddingAndCancelsOlderAssembly()
    {
        Receive(3, ChannelFlagFirst, 9);
        Receive(1, Both, 4, 0, 0);
        Reject(() => Receive(3, ChannelFlagLast, 1, 2));
        CollectionAssert.AreEqual(new byte[] { 4 }, _a.Messages.Single());
    }

    [TestMethod]
    public void RestartOnOneBindingLeavesTheOtherAssemblyIntact()
    {
        Receive(7, ChannelFlagFirst, 1, 2, 3);
        Assert.IsTrue(_mux.TryProcessChannelData(5, Chunk(2, ChannelFlagFirst, 8), null));
        Receive(2, ChannelFlagFirst, 4);
        Assert.IsTrue(_mux.TryProcessChannelData(5, Chunk(2, ChannelFlagLast, 9), null));
        Assert.IsEmpty(_a.Messages);
        Receive(2, ChannelFlagLast, 5);
        CollectionAssert.AreEqual(new byte[] { 4, 5 }, _a.Messages.Single());
        CollectionAssert.AreEqual(new byte[] { 8, 9 }, _b.Messages.Single());
    }

    [TestMethod]
    public void DisconnectThenRebindDoesNotReviveFragments()
    {
        Receive(2, ChannelFlagFirst, 1);
        _mux.DisconnectAll();
        Assert.AreEqual((ushort)0, _a.Id);
        Assert.IsFalse(_mux.TryProcessChannelData(4, [], null));
        _mux.BindServerChannelIds([0, 4]);
        Reject(() => Receive(2, ChannelFlagLast, 2));
        Receive(1, Both, 7);
        Assert.IsEmpty(_a.Messages);
        CollectionAssert.AreEqual(new byte[] { 7 }, _b.Messages.Single());
    }

    [TestMethod]
    [DataRow(ChannelFlagFirst)]
    [DataRow(Both)]
    public void StaticCompressionIsRejectedBeforeDelivery(uint flags)
    {
        Reject(() => Receive(1, flags | ChannelFlagCompressed, 0));
        Assert.IsEmpty(_a.Messages);
    }

    [TestMethod]
    [DataRow(Limit + 1, ChannelFlagFirst)]
    [DataRow(uint.MaxValue, Both)]
    public void OverQuotaHasItsOwnError(uint length, uint flags)
    {
        Reject(() => Receive(length, flags), HvRdpErrorCode.QuotaExceeded);
        Assert.IsEmpty(_a.Messages);
    }

    [TestMethod, DoNotParallelize]
    public void ExactQuotaDeliversFirstAndFinalBytesOnlyOnce()
    {
        var block = Chunk(Limit, 0, new byte[ChannelChunkLength]);
        Receive(Limit, ChannelFlagFirst, 0x71);
        int remaining = (int)Limit - 1;
        while (remaining > ChannelChunkLength)
        {
            Assert.IsTrue(_mux.TryProcessChannelData(4, block, null));
            remaining -= ChannelChunkLength;
        }
        Assert.IsEmpty(_a.Messages);
        byte[] tail = new byte[remaining];
        tail[^1] = 0x72;
        Receive(Limit, ChannelFlagLast, tail);
        var message = _a.Messages.Single();
        Assert.AreEqual((int)Limit, message.Length);
        Assert.AreEqual((byte)0x71, message[0]);
        Assert.AreEqual((byte)0x72, message[^1]);
        Assert.IsFalse(message.AsSpan(1, message.Length - 2).ContainsAnyExcept((byte)0));
    }

    [TestMethod]
    [DataRow(0, false, 1)]
    [DataRow(1599, true, 1)]
    [DataRow(1600, false, 1)]
    [DataRow(1601, true, 2)]
    [DataRow(3200, true, 2)]
    [DataRow(3201, false, 3)]
    public void ChunkBoundariesAndFlagsRoundTrip(int size, bool show, int count)
    {
        ushort id = show ? _b.Id : _a.Id;
        byte[] original = Pattern(size);
        _mux.SendChannelPdu(id, original);
        Assert.HasCount(count, _sent);
        for (int i = 0; i < count; i++)
        {
            var (binding, packet) = _sent[i];
            Assert.AreEqual(id, binding);
            Assert.AreEqual(size, ReadInt32LittleEndian(packet));
            uint flags = show ? ChannelFlagShowProtocol : 0;
            if (i == 0) flags |= ChannelFlagFirst;
            if (i == count - 1) flags |= ChannelFlagLast;
            Assert.AreEqual(flags, ReadUInt32LittleEndian(packet.AsSpan(4)));
            Assert.AreEqual(8 + Math.Min(1600, size - 1600 * i), packet.Length);
            Assert.IsTrue(_mux.TryProcessChannelData(id, packet, null));
        }
        CollectionAssert.AreEqual(original, (show ? _b : _a).Messages.Single());
    }

    [TestMethod]
    [DataRow(56, "small")]
    [DataRow(57, "raw")]
    [DataRow(1600, "raw")]
    [DataRow(1601, "whole")]
    public void QueueTakesOneSnapshotAtEachRoutingBoundary(int size, string route)
    {
        List<(string Route, byte[] Data)> writes = [];
        var mux = new StaticChannelMux((_, p) => writes.Add(("raw", p[8..])),
            enqueueWhole: (_, p, show) =>
            {
                Assert.IsTrue(show);
                writes.Add(("whole", p));
            })
        {
            EnqueueSmall = (_, p) => writes.Add(("small", p[8..].ToArray()))
        };
        mux.Register(_b);
        mux.BindServerChannelIds([5]);
        var payload = Pattern(size);
        mux.SendChannelPdu(5, payload);
        Array.Clear(payload);
        Assert.AreEqual(route, writes.Single().Route);
        CollectionAssert.AreEqual(Pattern(size), writes[0].Data);
    }
}

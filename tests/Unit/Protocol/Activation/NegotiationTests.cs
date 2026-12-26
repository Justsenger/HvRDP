using System.Buffers.Binary;
using System.Text;
using HvRDP.Channels;
using HvRDP.Protocol;
using HvRDP.Transport;
using static HvRDP.Tests.ProtocolActivation.Packets;

namespace HvRDP.Tests.ProtocolActivation;

[TestClass]
public sealed class NegotiationTests
{
    private static byte[] Confirm(byte type = 2, uint value = 2)
        => [3, 0, 0, 19, 14, 0xD0, 0, 0, 0, 0, 0, type, 0x21, 8, 0, .. Le32(value)];

    [TestMethod]
    [DataRow(0u, 0u)]
    [DataRow(1u, 1u)]
    [DataRow(2u, 2u)]
    [DataRow(8u, 0u)]
    [DataRow(11u, 3u)]
    public void ConnectionRequestOmitsHybridExWithoutChangingOtherOffers(uint offer, uint expected)
    {
        var request = X224Negotiation.BuildConnectionRequest(offer);
        Assert.AreEqual("030000130EE0000000000001000800", Convert.ToHexString(request.AsSpan(0, 15)));
        Assert.AreEqual(expected, Dword(request, 15));
    }

    [TestMethod]
    [DataRow(0u)]
    [DataRow(1u)]
    [DataRow(2u)]
    public void NegotiatedSingleSelectionRetainsFlags(uint protocol)
    {
        Assert.IsTrue(X224Negotiation.TryParseConnectionConfirm(Confirm(2, protocol), out var result));
        Assert.AreEqual(new X224ConnectionConfirmResult(true, protocol, 0x21, 0), result);
    }

    [TestMethod]
    public void ElevenByteConfirmSelectsLegacyRdp()
    {
        Assert.IsTrue(X224Negotiation.TryParseConnectionConfirm(
            [3, 0, 0, 11, 6, 0xD0, 0, 0, 0, 0, 0], out var result));
        Assert.AreEqual(new X224ConnectionConfirmResult(true, 0, 0, 0), result);
    }

    [TestMethod]
    [DataRow(3u)]
    [DataRow(4u)]
    [DataRow(8u)]
    [DataRow(10u)]
    [DataRow(0x80000001u)]
    public async Task MultipleOrUnofferedSelectionsStopBeforeConnectInitial(uint protocol)
    {
        await using var link = new MemoryConnection(Confirm(2, protocol), handshake: true);
        var ex = await Assert.ThrowsExactlyAsync<HvRdpProtocolException>(link.Handshake)
            .WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(HvRdpErrorCode.ProtocolViolation, ex.ErrorCode);
        CollectionAssert.AreEqual(X224Negotiation.BuildConnectionRequest(), link.Output.ToArray());
    }

    [TestMethod]
    [DataRow(1u)]
    [DataRow(3u)]
    [DataRow(8u)]
    [DataRow(uint.MaxValue)]
    public async Task NegotiationFailureIsAnOpaqueCodeEvenIfItLooksLikeProtocolBits(uint code)
    {
        byte[] response = Confirm(3, code);
        Assert.IsTrue(X224Negotiation.TryParseConnectionConfirm(response, out var result));
        Assert.AreEqual(new X224ConnectionConfirmResult(false, 0, 0x21, code), result);
        await using var link = new MemoryConnection(response, handshake: true);
        var ex = await Assert.ThrowsExactlyAsync<HvRdpProtocolException>(link.Handshake)
            .WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(HvRdpErrorCode.SecurityLayerFailed, ex.ErrorCode);
        StringAssert.Contains(ex.Message, $"0x{code:X8}");
        Assert.HasCount(1, Frames(link.Output));
    }

    [TestMethod]
    [DataRow(0, 2)]
    [DataRow(3, 18)]
    [DataRow(4, 5)]
    [DataRow(4, 13)]
    [DataRow(4, 15)]
    [DataRow(5, 0xE0)]
    [DataRow(11, 1)]
    [DataRow(13, 7)]
    [DataRow(14, 1)]
    public void ConfirmEnvelopeMustMatchNestedFields(int offset, int value)
    {
        byte[] frame = Confirm();
        frame[offset] = (byte)value;
        Assert.IsFalse(X224Negotiation.TryParseConnectionConfirm(frame, out var result));
        Assert.AreEqual(default, result);
    }

    private static byte[] Conference(params byte[][] blocks)
    {
        byte[] body = [.. blocks.SelectMany(x => x)];
        byte[] inner = [0x14, 0x76, 0x0A, 1, 1, 0, 1, 0xC0, 0, .. "McDn"u8, .. PerSize(body.Length), .. body];
        return [0, 5, 0, 0x14, 0x7C, 0, 1, .. PerSize(inner.Length), .. inner];
    }

    private static byte[] Core(bool skip = true)
        => Block(0x0C01, [.. Le32(0x80011), .. Le32(2), .. Le32(skip ? 8u : 0u)]);

    private static byte[] Net(ushort[] ids, bool pad = true, ushort io = Io)
    {
        byte[] padding = pad && ids.Length % 2 != 0 ? [0, 0] : [];
        return Block(0x0C03, [.. Le16(io), .. Le16(ids.Length), .. ids.SelectMany(id => Le16(id)), .. padding]);
    }

    private static byte[] NoEncryption() => Block(0x0C02, new byte[8]);
    private static byte[] Msg(ushort id = Message) => Block(0x0C04, Le16(id));

    [TestMethod]
    [DataRow(1)]
    [DataRow(6)]
    [DataRow(7)]
    [DataRow(8)]
    [DataRow(10)]
    [DataRow(12)]
    [DataRow(20)]
    [DataRow(21)]
    public void IncompleteConferencePrefixCannotProduceBindings(int size)
    {
        byte[] packet = Conference(Core());
        Assert.IsFalse(GccConference.TryParseConferenceCreateResponse(packet.AsSpan(0, size), out var info));
        Assert.AreEqual(default, info);
    }

    [TestMethod]
    [DataRow(4, 0x7B)]
    [DataRow(9, 0xFF)]
    [DataRow(13, 1)]
    [DataRow(14, 0)]
    [DataRow(15, 0x80)]
    [DataRow(16, 1)]
    [DataRow(20, 0)]
    public void ConferenceRejectsWrongOidResultOrSetHeader(int field, int value)
    {
        byte[] packet = Conference(Core());
        packet[field] = (byte)value;
        Assert.IsFalse(GccConference.TryParseConferenceCreateResponse(packet, out _));
    }

    [TestMethod]
    public void ClientKeyCannotStandInForServerKey()
    {
        byte[] packet = Conference(Core(), NoEncryption(), Net([1004]));
        "Duca"u8.CopyTo(packet.AsSpan(17));
        Assert.IsFalse(GccConference.TryParseConferenceCreateResponse(packet, out _));
    }

    [TestMethod]
    [DataRow("CSNM")]
    [DataRow("MNSC")]
    [DataRow("NMSC")]
    [DataRow("SNM")]
    [DataRow("CNM")]
    [DataRow("CSM")]
    [DataRow("CSN")]
    [DataRow("CCSNM")]
    [DataRow("CSSNM")]
    [DataRow("CSNNM")]
    [DataRow("CSNMM")]
    public void BlockOrderOmissionAndIdenticalRepeatsDoNotInventChannelBindings(string order)
    {
        var blocks = new Dictionary<char, byte[]>
        {
            ['C'] = Core(),
            ['S'] = Block(0x0C02, [.. Le32(2), .. Le32(3), .. Le32(2), .. Le32(1), 9, 8, 7]),
            ['N'] = Net([1004, 1005], io: 1010),
            ['M'] = Msg()
        };
        byte[] packet = Conference(order.Select(c => blocks[c]).ToArray());
        Assert.IsTrue(GccConference.TryParseConferenceCreateResponse(packet, out var info));
        Assert.AreEqual(order.Contains('C'), info.SkipChannelJoinSupported);
        Assert.AreEqual(order.Contains('C') ? 0x80011u : 0x80004u, info.ServerRdpVersion);
        Assert.AreEqual(order.Contains('M') ? Message : (ushort)0, info.MessageChannelId);
        Assert.AreEqual(order.Contains('N') ? (ushort)1010 : Io, info.IoChannelId);
        CollectionAssert.AreEqual(order.Contains('N') ? new ushort[] { 1004, 1005 } : [], info.StaticChannelIds);
        Assert.AreEqual(order.Contains('S') ? 2u : 0u, info.EncryptionMethod);
        Assert.AreEqual(order.Contains('S') ? 3u : 0u, info.EncryptionLevel);
        CollectionAssert.AreEqual(order.Contains('S') ? new byte[] { 9, 8 } : [], info.ServerRandom);
        CollectionAssert.AreEqual(order.Contains('S') ? new byte[] { 7 } : [], info.ServerCertificateBlob);
    }

    [TestMethod]
    [DataRow(0, true)]
    [DataRow(1, true)]
    [DataRow(1, false)]
    [DataRow(2, true)]
    [DataRow(3, false)]
    public void NetworkTableStopsAtDeclaredCountAndNextBlockKeepsItsId(int count, bool pad)
    {
        ushort[] ids = [1004, 1005, 1006];
        byte[] packet = Conference(Core(), Net(ids[..count], pad), Msg());
        Assert.IsTrue(GccConference.TryParseConferenceCreateResponse(packet, out var info));
        CollectionAssert.AreEqual(ids[..count], info.StaticChannelIds);
        Assert.AreEqual(Message, info.MessageChannelId);
    }

    [TestMethod]
    [DataRow("010C07")]
    [DataRow("010C0700040008")]
    [DataRow("020C0B0000000000000000")]
    [DataRow("030C0700EB0301")]
    [DataRow("030C0900EB030100EC")]
    [DataRow("040C0500F0")]
    [DataRow("040C0600F0")]
    [DataRow("040C0300")]
    public void IncompleteServerBlockRejectsWholeConference(string block)
    {
        Assert.IsFalse(GccConference.TryParseConferenceCreateResponse(
            Conference(Core(), Convert.FromHexString(block)), out var info));
        Assert.AreEqual(default, info);
    }

    [TestMethod]
    [DataRow(false, "", 0)]
    [DataRow(true, "", 0)]
    [DataRow(false, "drdynvc", 1)]
    [DataRow(true, "longname", 1)]
    [DataRow(true, "a", 2)]
    public void RequestDistinguishesMessageChannelAndFixedNameSlots(bool enhanced, string name, int count)
    {
        StaticChannelDefinition[] defs = [new(name, GccConference.ChannelOptionInitialized), new("sound", 1)];
        byte[] request = GccConference.BuildConferenceCreateRequest(1025, 768, 100, 2, enhanced, defs[..count], "TEST");
        Assert.IsTrue(request.AsSpan(17, 4).SequenceEqual("Duca"u8));
        Assert.AreEqual(request.Length - 9, NetworkWord(request, 7) & 0x3FFF);
        Assert.AreEqual(request.Length - 23, NetworkWord(request, 21) & 0x3FFF);
        var blocks = Blocks(request.AsSpan(23));
        Assert.AreEqual(enhanced, blocks.ContainsKey(0xC006));
        Assert.AreEqual(enhanced ? 0x480 : 0, Word(blocks[0xC001], 144) & 0x480);
        Assert.AreEqual(enhanced ? 1024 : 1025, (int)Word(blocks[0xC001], 8));
        Assert.AreEqual(count != 0, blocks.ContainsKey(0xC003));
        if (count == 0) return;
        byte[] network = blocks[0xC003];
        Assert.AreEqual((uint)count, Dword(network, 4));
        Assert.HasCount(8 + count * 12, network);
        for (int i = 0; i < count; i++)
        {
            string slot = Encoding.ASCII.GetString(network, 8 + i * 12, 8);
            Assert.AreEqual(defs[i].Name.PadRight(7, '\0')[..7] + "\0", slot);
            Assert.AreEqual(defs[i].Options, Dword(network, 16 + i * 12));
        }
    }

    private sealed class Handler(string name) : IStaticChannelHandler
    {
        public string Name => name;
        public uint Options => 0;
        public ushort? BoundId { get; private set; }
        public int Received { get; private set; }
        public void OnConnected(ushort channelId) => BoundId = channelId;
        public void OnDataReceived(ReadOnlySpan<byte> completePdu) => Received++;
        public void OnDisconnected() => BoundId = null;
    }

    [TestMethod]
    [DataRow("extra")]
    [DataRow("missing")]
    [DataRow("zero")]
    [DataRow("duplicate")]
    public void OnlyRequestedNonzeroIdsHaveOneReachableOwner(string scenario)
    {
        var mux = new StaticChannelMux((_, _) => Assert.Fail());
        Handler[] handlers = [new("one"), new("two")];
        foreach (var handler in handlers) mux.Register(handler);
        ushort[] ids = scenario switch
        {
            "extra" => [1004, 1005, 1006],
            "missing" => [1004],
            "zero" => [0, 1005],
            "duplicate" => [1004, 1004],
            _ => throw new ArgumentException(scenario)
        };
        Assert.IsTrue(GccConference.TryParseConferenceCreateResponse(Conference(Net(ids)), out var info));
        mux.BindServerChannelIds(info.StaticChannelIds);
        foreach (ushort id in ids.Distinct())
        {
            bool routed = mux.TryProcessChannelData(id, [1, 0, 0, 0, 3, 0, 0, 0, 42], null);
            Assert.AreEqual(id != 0 && id != 1006, routed);
        }
        for (int i = 0; i < handlers.Length; i++)
        {
            bool assigned = i < ids.Length && ids[i] != 0;
            if (assigned && scenario != "duplicate") Assert.AreEqual(ids[i], handlers[i].BoundId);
            if (!assigned) Assert.IsNull(handlers[i].BoundId);
            Assert.AreEqual(handlers[i].BoundId.HasValue ? 1 : 0, handlers[i].Received,
                $"OnConnected and dispatch disagree for {handlers[i].Name}.");
        }
    }

    private static byte[] Join(ushort requested, ushort? joined)
        => Tpkt([(byte)(joined.HasValue ? 0x3E : 0x3C), 0, 0, 6, .. Be16(requested),
            .. (joined.HasValue ? Be16(joined.Value) : Array.Empty<byte>())]);

    [TestMethod]
    [DataRow(true, true)]
    [DataRow(true, false)]
    [DataRow(false, true)]
    [DataRow(false, false)]
    public async Task JoinChecksReturnedChannelAgainstPendingRequest(bool explicitId, bool matching)
    {
        ushort actual = matching ? Message : Io;
        byte[] confirm = explicitId ? Join(Message, actual) : Join(actual, null);
        await using var link = new MemoryConnection(confirm);
        var join = RdpHandshake.JoinMcsChannelAsync(link.Run.Transport, link.Run.Reader, User, Message, CancellationToken.None);
        if (matching)
            await join.WaitAsync(TimeSpan.FromSeconds(5));
        else
        {
            var ex = await Assert.ThrowsExactlyAsync<HvRdpProtocolException>(() => join)
                .WaitAsync(TimeSpan.FromSeconds(5));
            Assert.AreEqual(HvRdpErrorCode.ProtocolViolation, ex.ErrorCode);
        }
        CollectionAssert.AreEqual(Tpkt([0x38, 0, 6, .. Be16(Message)]), link.Output.ToArray());
    }

    private static byte[] BerSize(int size) => size switch
    {
        < 128 => [(byte)size],
        < 256 => [0x81, (byte)size],
        _ => [0x82, .. Be16(size)]
    };

    private static byte[] ConnectResponse(byte[] gcc, int parameterBytes = 26)
    {
        byte[] parameters = Convert.FromHexString("020122020102020100020101020100020101020300FFFF020102");
        byte[] content = [0x0A, 1, 0, 2, 1, 1, 0x30, (byte)parameterBytes, .. parameters[..parameterBytes],
            4, .. BerSize(gcc.Length), .. gcc];
        return Tpkt([0x7F, 0x66, .. BerSize(content.Length), .. content]);
    }

    [TestMethod]
    [DataRow(19, "7F667F")]
    [DataRow(20, "7F668180")]
    [DataRow(144, "7F6681FF")]
    [DataRow(145, "7F66820100")]
    public void ConnectResponseCrossesBerLengthBoundariesWithNestedGcc(int padding, string header)
    {
        var bytes = ConnectResponse(Conference(Core(), NoEncryption(), Net([1004]),
            Block(0x7FFF, new byte[padding]), Msg()));
        Assert.AreEqual(header, Convert.ToHexString(bytes.AsSpan(7, header.Length / 2)));
        Assert.IsTrue(McsSession.TryParseConnectResponseTpkt(bytes, out var info));
        Assert.AreEqual(Message, info.MessageChannelId);
        CollectionAssert.AreEqual(new ushort[] { 1004 }, info.StaticChannelIds);
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(22)]
    [DataRow(23)]
    [DataRow(25)]
    public void DomainParametersCannotReadIntoFollowingOctetString(int bytes)
    {
        var packet = ConnectResponse(Conference(Core(), Net([1004])), bytes);
        Assert.IsFalse(McsSession.TryParseConnectResponseTpkt(packet, out var info));
        Assert.AreEqual(default, info);
    }

    [TestMethod]
    [DataRow(8, 0x65)]
    [DataRow(10, 0x02)]
    [DataRow(12, 1)]
    [DataRow(13, 0x04)]
    [DataRow(16, 0x04)]
    [DataRow(44, 0x02)]
    public void ConnectResponseValidatesEachNestedBerField(int offset, int replacement)
    {
        byte[] bytes = ConnectResponse(Conference(Core(), Net([1004])));
        Assert.AreNotEqual((byte)replacement, bytes[offset]);
        bytes[offset] = (byte)replacement;
        Assert.IsFalse(McsSession.TryParseConnectResponseTpkt(bytes, out var info));
        Assert.AreEqual(default, info);
    }

    [TestMethod]
    [DataRow(0, 0)]
    [DataRow(1004, 0)]
    [DataRow(1004, 1004)]
    [DataRow(1004, 1005)]
    public async Task HandshakeJoinsOnlyBoundStaticChannelsOnce(int first, int second)
    {
        ushort[] ids = [(ushort)first, (ushort)second];
        byte[] gcc = Conference(Core(false), NoEncryption(), Net(ids));
        byte[] wire = [.. Confirm(), .. ConnectResponse(gcc), .. Tpkt([0x2E, 0, 0, 6]),
            .. Join(User, User), .. Join(Io, Io),
            .. ids.Where(id => id != 0).SelectMany(id => Join(id, id)), .. Indication(Demand())];
        await using var link = new MemoryConnection(wire, handshake: true);
        Assert.HasCount(1, link.Run.Channels.GetDefinitions());
        await link.Handshake().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual((ushort)first, link.Run.Dynamic.StaticChannelId);
        ushort[] targets = Frames(link.Output).Skip(4).TakeWhile(f => f[7] == 0x38)
            .Select(f => NetworkWord(f, 10)).ToArray();
        ushort[] expected = first == 0 ? [User, Io] : [User, Io, (ushort)first];
        CollectionAssert.AreEqual(expected, targets,
            $"Bound static ID {first}, observed joins [{string.Join(", ", targets)}].");
    }

    [TestMethod]
    [DataRow(false, false, false)]
    [DataRow(false, true, false)]
    [DataRow(true, false, true)]
    [DataRow(true, true, true)]
    [DataRow(true, false, false)]
    [DataRow(true, true, false)]
    public async Task SkipJoinChangesOnlyJoinPhaseOfMemoryHandshake(bool enhanced, bool skip, bool message)
    {
        byte[] gcc = Conference(Core(skip), NoEncryption(), Net([1004]), message ? Msg() : []);
        ushort[] joins = skip ? [] : message ? [User, Io, 1004, Message] : [User, Io, 1004];
        byte[] wire = [.. Confirm(), .. ConnectResponse(gcc), .. Tpkt([0x2E, 0, 0, 6]),
            .. joins.SelectMany(id => Join(id, id)), .. Indication(Demand())];
        await using var link = new MemoryConnection(wire, enhanced, handshake: true);
        var connected = await link.Handshake().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(new HvRdpConnectedInfo(enhanced, enhanced, enhanced, 2), connected);
        Assert.AreEqual((User, Io, message ? Message : (ushort)0, Share),
            (link.Run.UserId, link.Run.IoId, link.Run.MessageId, link.Run.ShareId));
        var frames = Frames(link.Output);
        Assert.HasCount(10 + joins.Length, frames);
        Assert.AreEqual(3u, Dword(frames[0], 15));
        Assert.AreEqual((ushort)0x7F65, BinaryPrimitives.ReadUInt16BigEndian(frames[1].AsSpan(7)));
        CollectionAssert.AreEqual(Tpkt([4, 1, 0, 1, 0]), frames[2]);
        CollectionAssert.AreEqual(Tpkt([0x28]), frames[3]);
        for (int i = 0; i < joins.Length; i++)
            CollectionAssert.AreEqual(Tpkt([0x38, 0, 6, .. Be16(joins[i])]), frames[4 + i]);
        Assert.AreEqual(RdpActivationAndPdu.SecInfoPkt, Word(SentBody(frames[^6])));
        var caps = ConfirmCaps(SentBody(frames[^5]));
        Assert.AreEqual(enhanced ? 0x1BD : 0x13D, (int)Word(caps[13], 4));
    }
}

using System.Buffers;
using System.Buffers.Binary;
using HvRDP.Protocol;

namespace HvRDP.Tests.ProtocolActivation;

[TestClass]
public sealed class CodecTests
{
    [TestMethod]
    [DataRow(0, "00")]
    [DataRow(1, "01")]
    [DataRow(127, "7F")]
    [DataRow(128, "8080")]
    [DataRow(255, "80FF")]
    [DataRow(256, "8100")]
    [DataRow(16383, "BFFF")]
    public void PerLengthConsumesExactlyOneDeterminant(int size, string hex)
    {
        var writer = new ArrayBufferWriter<byte>();
        BerPerCodec.WritePerLength(writer, size);
        Assert.AreEqual(hex, Convert.ToHexString(writer.WrittenSpan));

        ReadOnlySpan<byte> wire = [.. Convert.FromHexString(hex), 0x5A];
        Assert.IsTrue(BerPerCodec.TryReadPerLength(ref wire, out ushort length));
        Assert.AreEqual(size, (int)length);
        Assert.IsTrue(wire.SequenceEqual([(byte)0x5A]));
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("80")]
    [DataRow("BF")]
    [DataRow("C0")]
    [DataRow("C000")]
    public void IncompleteOrFragmentedPerLengthMustNotConsumeBytes(string hex)
    {
        byte[] bytes = Convert.FromHexString(hex);
        ReadOnlySpan<byte> wire = bytes;
        Assert.IsFalse(BerPerCodec.TryReadPerLength(ref wire, out ushort length),
            $"Unsupported length {hex} decoded as {length}.");
        Assert.AreEqual((ushort)0, length);
        Assert.IsTrue(wire.SequenceEqual(bytes));
    }

    [TestMethod]
    public void PerAndMcsWritersRejectFirstFragmentedSize()
    {
        var writer = new ArrayBufferWriter<byte>();
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => BerPerCodec.WritePerLength(writer, 0x4000));
        Assert.AreEqual(0, writer.WrittenCount);
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() =>
            McsSession.BuildSendDataRequestTpkt(1001, 1003, new byte[0x4000]));
    }

    [TestMethod]
    [DataRow(0u, "0100")]
    [DataRow(255u, "01FF")]
    [DataRow(256u, "020100")]
    [DataRow(65535u, "02FFFF")]
    [DataRow(65536u, "0400010000")]
    [DataRow(uint.MaxValue, "04FFFFFFFF")]
    public void PerIntegerSelectsSupportedWidth(uint value, string hex)
    {
        var writer = new ArrayBufferWriter<byte>();
        BerPerCodec.WritePerInteger(writer, value);
        Assert.AreEqual(hex, Convert.ToHexString(writer.WrittenSpan));
        ReadOnlySpan<byte> wire = Convert.FromHexString(hex);
        Assert.IsTrue(BerPerCodec.TryReadPerInteger(ref wire, out uint read));
        Assert.AreEqual(value, read);
        Assert.IsTrue(wire.IsEmpty);
    }

    [TestMethod]
    [DataRow("0100", 1257)]
    [DataRow("0000", 1001)]
    [DataRow("FC16", 65535)]
    public void BiasedUserIdHasBigEndianOffset(string hex, int channel)
    {
        ReadOnlySpan<byte> wire = Convert.FromHexString(hex);
        Assert.IsTrue(BerPerCodec.TryReadPerInteger16(ref wire, 1001, out ushort actual));
        Assert.IsTrue(wire.IsEmpty);
        Assert.AreEqual((ushort)channel, actual);
        var writer = new ArrayBufferWriter<byte>();
        BerPerCodec.WritePerInteger16(writer, actual, 1001);
        Assert.AreEqual(hex, Convert.ToHexString(writer.WrittenSpan));
    }

    [TestMethod]
    [DataRow("00")]
    [DataRow("FC17")]
    public void IncompleteOrOutOfRangeUserIdPreservesCursor(string hex)
    {
        ReadOnlySpan<byte> wire = Convert.FromHexString(hex);
        Assert.IsFalse(BerPerCodec.TryReadPerInteger16(ref wire, 1001, out ushort value));
        Assert.AreEqual((ushort)0, value);
        Assert.AreEqual(hex, Convert.ToHexString(wire));
    }

    [TestMethod]
    [DataRow(30, 0, "7E00")]
    [DataRow(31, 1, "7F1F01")]
    [DataRow(101, 127, "7F657F")]
    [DataRow(102, 128, "7F668180")]
    [DataRow(101, 255, "7F6581FF")]
    [DataRow(102, 256, "7F66820100")]
    [DataRow(102, 65535, "7F6682FFFF")]
    public void BerApplicationLengthLeavesNextElementUntouched(int tag, int size, string header)
    {
        var writer = new ArrayBufferWriter<byte>();
        BerPerCodec.WriteBerApplicationHeader(writer, (byte)tag, size);
        Assert.AreEqual(header, Convert.ToHexString(writer.WrittenSpan));
        byte[] body = new byte[size];
        Array.Fill(body, (byte)0xAB);
        ReadOnlySpan<byte> wire = [.. Convert.FromHexString(header), .. body, 4, 0];
        Assert.IsTrue(BerPerCodec.TryReadBerApplicationTag(ref wire, (byte)tag, out var actual));
        Assert.IsTrue(actual.SequenceEqual(body));
        Assert.AreEqual("0400", Convert.ToHexString(wire));
    }

    [TestMethod]
    [DataRow("7F")]
    [DataRow("7F6500")]
    [DataRow("7F66")]
    [DataRow("7F660201")]
    [DataRow("7F6680")]
    [DataRow("7F668201")]
    [DataRow("7F668101")]
    [DataRow("7F6684FFFFFFFF")]
    [DataRow("7F66850000000000")]
    public void BadConnectResponseHeaderIsAtomic(string hex)
    {
        ReadOnlySpan<byte> wire = Convert.FromHexString(hex);
        Assert.IsFalse(BerPerCodec.TryReadBerApplicationTag(ref wire, 102, out var body));
        Assert.IsTrue(body.IsEmpty);
        Assert.AreEqual(hex, Convert.ToHexString(wire));
    }

    [TestMethod]
    [DataRow(0u, "020100")]
    [DataRow(0x7Fu, "02017F")]
    [DataRow(0x80u, "02020080")]
    [DataRow(0x7FFFu, "02027FFF")]
    [DataRow(0x8000u, "0203008000")]
    [DataRow(0x10000u, "0203010000")]
    [DataRow(0x7FFFFFu, "02037FFFFF")]
    [DataRow(0x800000u, "020400800000")]
    [DataRow(0x7FFFFFFFu, "02047FFFFFFF")]
    [DataRow(0x80000000u, "02050080000000")]
    [DataRow(uint.MaxValue, "020500FFFFFFFF")]
    public void BerIntegerKeepsPositiveSignAcrossWidthChanges(uint expected, string hex)
    {
        var writer = new ArrayBufferWriter<byte>();
        BerPerCodec.WriteBerInteger(writer, expected);
        Assert.AreEqual(hex, Convert.ToHexString(writer.WrittenSpan));
        ReadOnlySpan<byte> wire = Convert.FromHexString(hex);
        Assert.IsTrue(BerPerCodec.TryReadBerInteger(ref wire, out uint actual));
        Assert.AreEqual(expected, actual);
        Assert.IsTrue(wire.IsEmpty);
    }

    [TestMethod]
    [DataRow(0, "00")]
    [DataRow(127, "7F")]
    [DataRow(128, "8080")]
    [DataRow(16383, "BFFF")]
    public void SendDataHeaderAndIndicationSliceMatchPayload(int size, string determinant)
    {
        byte[] body = new byte[size];
        for (int i = 0; i < size; ++i) body[i] = (byte)(i + 1);
        int offset = 13 + determinant.Length / 2;
        byte[] dest = new byte[offset + size + 1];
        dest[^1] = 0xA5;
        int written = McsSession.WriteSendDataRequestTpkt(1007, 1003, body, dest);
        Assert.AreEqual(dest.Length - 1, written);
        Assert.AreEqual((byte)0xA5, dest[^1]);
        Assert.AreEqual(written, (int)BinaryPrimitives.ReadUInt16BigEndian(dest.AsSpan(2)));
        Assert.AreEqual("02F08064000603EB70" + determinant, Convert.ToHexString(dest.AsSpan(4, offset - 4)));
        dest[7] = 0x68;
        Assert.IsTrue(McsSession.TryInspectDomainPduTpkt(dest.AsMemory(0, written), out var type, out var data, out _));
        Assert.AreEqual(McsDomainPduType.SendDataIndication, type);
        Assert.AreEqual((ushort)1007, data.InitiatorUserId);
        Assert.AreEqual((ushort)1003, data.ChannelId);
        Assert.IsTrue(data.Payload.Span.SequenceEqual(body));
    }

    [TestMethod]
    [DataRow("00EE", true)]
    [DataRow("03010203", false)]
    [DataRow("04010203", false)]
    public void PerIntegerLengthControlsConsumption(string hex, bool success)
    {
        ReadOnlySpan<byte> bytes = Convert.FromHexString(hex);
        Assert.AreEqual(success, BerPerCodec.TryReadPerInteger(ref bytes, out uint value));
        Assert.AreEqual(0u, value);
        Assert.AreEqual(success ? "EE" : hex, Convert.ToHexString(bytes));
    }

    [TestMethod]
    [DataRow("0200")]
    [DataRow("02050100000000")]
    [DataRow("0206000000000001")]
    public void OutOfRangeBerIntegerCannotConsumeNextValue(string hex)
    {
        ReadOnlySpan<byte> bytes = Convert.FromHexString(hex);
        Assert.IsFalse(BerPerCodec.TryReadBerInteger(ref bytes, out uint value));
        Assert.AreEqual(0u, value);
        Assert.AreEqual(hex, Convert.ToHexString(bytes));
    }

    [TestMethod]
    public void UserIdBelowBaseFailsBeforeAnyWrite()
    {
        var writer = new ArrayBufferWriter<byte>();
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => BerPerCodec.WritePerInteger16(writer, 1000, 1001));
        Assert.AreEqual(0, writer.WrittenCount);
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => McsSession.BuildChannelJoinRequestTpkt(1000, 1003));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => McsSession.BuildSendDataRequestTpkt(1000, 1003, [1]));
    }

    [TestMethod]
    [DataRow("2E")]
    [DataRow("3E000006")]
    [DataRow("2E010006")]
    [DataRow("2C00")]
    [DataRow("2E0000")]
    [DataRow("2E00FC17")]
    public void AttachConfirmNeedsSuccessfulResultAndCompleteInitiator(string hex)
    {
        byte[] frame = Packets.Tpkt(Convert.FromHexString(hex));
        Assert.IsFalse(McsSession.TryParseAttachUserConfirmTpkt(frame, out ushort id));
        Assert.AreEqual((ushort)0, id);
    }

    [TestMethod]
    [DataRow("3C00000603")]
    [DataRow("2E00000603EB")]
    [DataRow("3E01000603EB03EB")]
    public void FailedOrIncompleteJoinDoesNotAssignTarget(string hex)
    {
        byte[] frame = Packets.Tpkt(Convert.FromHexString(hex));
        Assert.IsFalse(McsSession.TryParseChannelJoinConfirmTpkt(frame, out ushort id));
        Assert.AreEqual((ushort)0, id);
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("68000603EB70")]
    [DataRow("68000603EB7080")]
    [DataRow("68000603EB700201")]
    public void IncompleteIndicationDoesNotExposeAPayloadSlice(string hex)
    {
        byte[] frame = Packets.Tpkt(Convert.FromHexString(hex));
        Assert.IsFalse(McsSession.TryInspectDomainPduTpkt(frame, out _, out var data, out var reason));
        Assert.AreEqual(default, data);
        Assert.AreEqual((ushort)0, reason);
    }
}

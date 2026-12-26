using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using HvRDP.Protocol;
using HvRDP.Security;
using static HvRDP.Security.StandardRdpSecurity;

namespace HvRDP.Tests.TransportSecurity;

[TestClass]
public sealed class PacketSecurityTests
{
    private static byte[] ClientRandom => Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();
    private static byte[] ServerRandom => Enumerable.Range(160, 32).Select(i => (byte)i).ToArray();

    internal static StandardRdpSecurity Layer(bool server, bool salted = true,
        uint method = EncryptionMethod128Bit, uint level = EncryptionLevelHigh) =>
        new(method, level, ClientRandom, ServerRandom, server, salted);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_encryptUseCount")]
    private static extern ref uint Sent(StandardRdpSecurity layer);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_decryptUseCount")]
    private static extern ref uint Received(StandardRdpSecurity layer);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_encryptChecksumUseCount")]
    private static extern ref uint SentChecksums(StandardRdpSecurity layer);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_decryptChecksumUseCount")]
    private static extern ref uint ReceivedChecksums(StandardRdpSecurity layer);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_encryptKey")]
    private static extern ref byte[] SendingKey(StandardRdpSecurity layer);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_decryptKey")]
    private static extern ref byte[] ReceivingKey(StandardRdpSecurity layer);

    [TestMethod]
    [DataRow(EncryptionMethod40Bit, true, false)]
    [DataRow(EncryptionMethod40Bit, false, true)]
    [DataRow(EncryptionMethod56Bit, true, true)]
    [DataRow(EncryptionMethod56Bit, false, false)]
    [DataRow(EncryptionMethod128Bit, true, false)]
    [DataRow(EncryptionMethod128Bit, true, true)]
    [DataRow(EncryptionMethod128Bit, false, true)]
    [DataRow(EncryptionMethod128Bit, false, false)]
    public void BothPacketKindsUseOneDirectionalRotationCounter(uint method, bool salted, bool fastFirst)
    {
        var sender = Layer(false, salted, method);
        var receiver = Layer(true, salted, method);
        byte[] initial = SendingKey(sender).ToArray();
        byte[] sample = new byte[9];
        for (uint number = 1; number <= 4097; number++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(sample, number);
            bool fast = (number % 2 != 0) == fastFirst;
            byte[] frame = fast ? sender.WrapFastPathInput(1, sample) : sender.WrapSlowPathPayload(0, sample);
            ReadOnlyMemory<byte> body = frame.AsMemory(fast ? 2 : 0);
            bool valid = fast
                ? receiver.TryReadFastPath((byte)(frame[0] >> 6), ref body)
                : receiver.TryReadSlowPath(ref body, true, out _);
            Assert.IsTrue(valid && body.Span.SequenceEqual(sample), $"Packet {number}");
            if (number < 4095) continue;
            uint count = number <= 4096 ? number : 1u;
            Assert.AreEqual(count, Sent(sender));
            Assert.AreEqual(count, Received(receiver));
            Assert.AreEqual(number, SentChecksums(sender));
            Assert.AreEqual(number, ReceivedChecksums(receiver));
            Assert.AreEqual(number <= 4096, initial.AsSpan().SequenceEqual(SendingKey(sender)));
            Assert.IsTrue(SendingKey(sender).AsSpan().SequenceEqual(ReceivingKey(receiver)));
            Assert.AreEqual(0u, Sent(receiver));
            Assert.AreEqual(0u, Received(sender));
        }
        ReadOnlySpan<byte> reverse = receiver.WrapSlowPathPayload(0, sample);
        Assert.IsTrue(sender.TryUnwrapSlowPathPayload(ref reverse, false, out _));
        Assert.IsTrue(reverse.SequenceEqual(sample));
        Assert.AreEqual(1u, Received(sender));
    }

    [TestMethod]
    [DataRow(false, false, 0)]
    [DataRow(false, true, 7)]
    [DataRow(true, true, 0)]
    [DataRow(true, false, 7)]
    [DataRow(false, true, 8)]
    [DataRow(true, true, 8)]
    public void InvalidMacOrChangedBodyDoesNotPublishPlaintext(bool fast, bool salted, int index)
    {
        var sender = Layer(true, salted);
        var receiver = Layer(false, salted);
        byte[] frame = fast ? sender.WrapFastPathInput(1, [0x31]) : sender.WrapSlowPathPayload(0, [0x31]);
        frame[(fast ? 2 : 4) + index] ^= 1;
        byte[] original = frame.ToArray();
        ReadOnlyMemory<byte> packet = frame.AsMemory(fast ? 2 : 0);
        var before = packet;
        bool ok = fast
            ? receiver.TryReadFastPath((byte)(frame[0] >> 6), ref packet)
            : receiver.TryReadSlowPath(ref packet, true, out _);
        Assert.IsFalse(ok);
        Assert.AreEqual(before, packet);
        CollectionAssert.AreEqual(original, frame);
    }

    [TestMethod]
    [DataRow(false, 0)]
    [DataRow(false, 3)]
    [DataRow(false, 4)]
    [DataRow(false, 11)]
    [DataRow(true, 0)]
    [DataRow(true, 7)]
    public void TruncatedHeaderCannotConsumeCipherState(bool fast, int size)
    {
        var receiver = Layer(false);
        byte[] input = new byte[size];
        if (!fast && size > 0) input[0] = (byte)SecurityHeader.SecEncrypt;
        ReadOnlySpan<byte> body = input;
        bool ok = fast ? receiver.TryUnwrapFastPathOutput(3, ref body)
            : receiver.TryUnwrapSlowPathPayload(ref body, true, out _);
        Assert.IsFalse(ok);
        Assert.AreEqual(0u, Received(receiver));
        Assert.AreEqual(0u, ReceivedChecksums(receiver));
        Assert.AreEqual(size, body.Length);
    }

    [TestMethod]
    [DataRow(EncryptionLevelClientCompatible, false, 0)]
    [DataRow(EncryptionLevelHigh, true, 0)]
    [DataRow(EncryptionLevelHigh, false, SecurityHeader.SecSecureChecksum)]
    [DataRow(EncryptionLevelHigh, true, SecurityHeader.SecInfoPkt)]
    [DataRow(EncryptionLevelHigh, false, SecurityHeader.SecHeartbeat)]
    public void SlowDataRequiresEncryption(uint level, bool explicitHeader, int flags)
    {
        var receiver = Layer(false, level: level);
        byte[] input = new byte[12];
        BinaryPrimitives.WriteUInt16LittleEndian(input, (ushort)flags);
        ReadOnlySpan<byte> body = input;
        Assert.IsFalse(receiver.TryReadSlowSpan(ref body, explicitHeader, out _));
        Assert.AreEqual(12, body.Length);
        Assert.AreEqual(0u, Received(receiver));
    }

    [TestMethod]
    [DataRow(EncryptionLevelClientCompatible, 0, false)]
    [DataRow(EncryptionLevelHigh, 0, true)]
    [DataRow(EncryptionLevelHigh, 1, false)]
    [DataRow(EncryptionLevelClientCompatible, 1, true)]
    public void FastDataRequiresEncryptionAtProtectedLevels(uint level, int flags, bool pooled)
    {
        var receiver = Layer(false, level: level);
        ReadOnlyMemory<byte> packet = new byte[] { 5, 0, 0 };
        var body = packet.Span;
        bool ok = pooled ? receiver.TryReadFastPath((byte)flags, ref packet)
            : receiver.TryUnwrapFastPathOutput((byte)flags, ref body);
        Assert.IsFalse(ok, $"Accepted plain Fast-Path at level {level}, flags={flags}.");
        Assert.AreEqual(0u, Received(receiver));
    }

    [TestMethod]
    [DataRow(SecurityHeader.SecLicensePkt)]
    [DataRow(SecurityHeader.SecHeartbeat)]
    [DataRow(SecurityHeader.SecAutodetectReq)]
    [DataRow(SecurityHeader.SecAutodetectRsp)]
    public void ExplicitControlHeaderIsRemovedWithoutAdvancingCounters(ushort flags)
    {
        var receiver = Layer(false);
        byte[] input = [0, 0, 0, 0, 0xA7];
        BinaryPrimitives.WriteUInt16LittleEndian(input, flags);
        ReadOnlyMemory<byte> body = input;
        Assert.IsTrue(receiver.TryReadSlowPath(ref body, true, out ushort parsed));
        Assert.AreEqual(flags, parsed);
        Assert.AreEqual("A7", Convert.ToHexString(body.Span));
        Assert.AreEqual(0u, Received(receiver));
    }

    [TestMethod]
    [DataRow(0, 32)]
    [DataRow(31, 32)]
    [DataRow(33, 32)]
    [DataRow(32, 0)]
    [DataRow(32, 31)]
    [DataRow(32, 33)]
    public void BothRandomsMustBeExactly32Bytes(int client, int server)
    {
        var ex = Assert.ThrowsExactly<HvRdpProtocolException>(() =>
            new StandardRdpSecurity(EncryptionMethod128Bit, EncryptionLevelHigh, new byte[client], new byte[server]));
        Assert.AreEqual(HvRdpErrorCode.SecurityLayerFailed, ex.ErrorCode);
    }

    [TestMethod]
    [DataRow(32767, false)]
    [DataRow(32768, false)]
    [DataRow(32768, true)]
    [DataRow(65535, false)]
    [DataRow(65535, true)]
    public void FastPathWriterCannotEmitAnAliasedLength(int total, bool encrypted)
    {
        // A long header leaves 15 bits for the full frame size. The event data
        // is opaque to the frame writer. Include the signature in the same limit.
        var sender = encrypted ? Layer(false) : null;
        byte[] events = new byte[total - 3 - (encrypted ? 8 : 0)];
        byte[]? result = null;
        try
        {
            result = FastPathCodec.WrapFastPathInputEvents(1, events, sender);
        }
        catch (ArgumentOutOfRangeException) when (total > 32767) { }
        catch (HvRdpProtocolException ex) when (total > 32767 && ex.ErrorCode == HvRdpErrorCode.QuotaExceeded) { }

        if (total > 32767)
        {
            if (result is not null)
            {
                int declared = BinaryPrimitives.ReadUInt16BigEndian(result.AsSpan(1)) & 0x7FFF;
                Assert.Fail($"Emitted {result.Length} bytes with a declared length of {declared}.");
            }
            if (sender is not null) Assert.AreEqual(0u, Sent(sender));
            return;
        }

        Assert.IsNotNull(result);
        Assert.AreEqual(total, result.Length);
        Assert.IsTrue(TpktFastPathFramer.TryInspectFrame(result, out var header, out _, out _));
        Assert.AreEqual(total, header.TotalLength);
        Assert.AreEqual(3, header.HeaderLength);
    }

    [TestMethod]
    [DataRow(117, 2, 127)]
    [DataRow(118, 3, 129)]
    [DataRow(192, 3, 203)]
    [DataRow(193, 3, 204)]
    [DataRow(32756, 3, 32767)]
    public void FastPacketLengthIncludesMacAndActualLengthField(int size, int header, int total)
    {
        byte[] payload = new byte[size];
        Array.Fill(payload, (byte)0x6D);
        byte[] wire = Layer(false).WrapFastPathInput(1, payload);
        Assert.AreEqual(total, wire.Length);
        Assert.IsTrue(TpktFastPathFramer.TryInspectFrame(wire, out var parsed, out _, out _));
        Assert.AreEqual(total, parsed.TotalLength);
        Assert.AreEqual(header, parsed.HeaderLength);
        ReadOnlySpan<byte> body = wire.AsSpan(header);
        Assert.IsTrue(Layer(true).TryUnwrapFastPathOutput((byte)(wire[0] >> 6), ref body));
        Assert.IsTrue(body.SequenceEqual(payload));
    }
}

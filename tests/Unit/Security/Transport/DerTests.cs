using System.Buffers;
using System.Formats.Asn1;
using HvRDP.Security;

namespace HvRDP.Tests.TransportSecurity;

[TestClass]
public sealed class DerTests
{
    [TestMethod]
    [DataRow(int.MinValue, "80000000")]
    [DataRow(-8388609, "FF7FFFFF")]
    [DataRow(-8388608, "800000")]
    [DataRow(-32769, "FF7FFF")]
    [DataRow(-32768, "8000")]
    [DataRow(-129, "FF7F")]
    [DataRow(-128, "80")]
    [DataRow(-1, "FF")]
    [DataRow(0, "00")]
    [DataRow(1, "01")]
    [DataRow(127, "7F")]
    [DataRow(128, "0080")]
    [DataRow(255, "00FF")]
    [DataRow(256, "0100")]
    [DataRow(32767, "7FFF")]
    [DataRow(32768, "008000")]
    [DataRow(8388607, "7FFFFF")]
    [DataRow(8388608, "00800000")]
    [DataRow(int.MaxValue, "7FFFFFFF")]
    public void IntegerHasMinimalSignedWidth(int number, string body)
    {
        byte[] encoded = Asn1DerWriter.EncodeInteger(number);
        Assert.AreEqual($"02{body.Length / 2:X2}{body}", Convert.ToHexString(encoded));
        var external = new AsnReader(encoded, AsnEncodingRules.DER);
        Assert.IsTrue(external.TryReadInt32(out var reference));
        Assert.AreEqual(number, reference);
        external.ThrowIfNotEmpty();
        var reader = new Asn1DerReader(encoded);
        Assert.IsTrue(reader.TryReadInt32(out int actual));
        Assert.AreEqual(number, actual);
        Assert.IsFalse(reader.HasData);
    }

    [TestMethod]
    [DataRow("0200")]
    [DataRow("02020000")]
    [DataRow("0202007F")]
    [DataRow("0202FFFF")]
    [DataRow("0202FF80")]
    [DataRow("0203000080")]
    [DataRow("0204FFFF7FFF")]
    public void DerRejectsEmptyOrRedundantSignOctets(string hex)
    {
        byte[] bytes = Convert.FromHexString(hex);
        var external = new AsnReader(bytes, AsnEncodingRules.DER);
        Assert.ThrowsExactly<AsnContentException>(() => external.ReadInteger());
        var reader = new Asn1DerReader(bytes);
        Assert.IsFalse(reader.TryReadInt32(out _), $"Accepted noncanonical INTEGER {hex}");
    }

    [TestMethod]
    [DataRow("02050080000000")]
    [DataRow("0205FF7FFFFFFF")]
    [DataRow("0204000102")]
    [DataRow("040100")]
    public void WrongTagTruncationOrInt32OverflowGivesNoNumber(string hex)
    {
        var reader = new Asn1DerReader(Convert.FromHexString(hex));
        Assert.IsFalse(reader.TryReadInt32(out int value));
        Assert.AreEqual(0, value);
    }

    [TestMethod]
    [DataRow(0, "00")]
    [DataRow(1, "01")]
    [DataRow(126, "7E")]
    [DataRow(127, "7F")]
    [DataRow(128, "8180")]
    [DataRow(255, "81FF")]
    [DataRow(256, "820100")]
    [DataRow(65535, "82FFFF")]
    [DataRow(65536, "83010000")]
    [DataRow(16777215, "83FFFFFF")]
    [DataRow(16777216, "8401000000")]
    [DataRow(int.MaxValue, "847FFFFFFF")]
    public void LengthTransitionsDoNotTouchGuardBytes(int length, string hex)
    {
        int size = Asn1DerWriter.GetLengthEncodingByteCount(length);
        Assert.AreEqual(hex.Length / 2, size);
        byte[] guard = [0xCC, 0, 0, 0, 0, 0, 0xDD];
        Asn1DerWriter.WriteLength(guard.AsSpan(1, size), length);
        Assert.AreEqual(hex, Convert.ToHexString(guard.AsSpan(1, size)));
        Assert.AreEqual((byte)0xCC, guard[0]);
        Assert.AreEqual((byte)0xDD, guard[^1]);
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(127)]
    [DataRow(128)]
    [DataRow(255)]
    [DataRow(256)]
    [DataRow(65532)]
    [DataRow(65535)]
    [DataRow(65536)]
    public void BothOctetWritersMatchDerAndMeasureExactlyOneRecord(int length)
    {
        byte[] value = new byte[length];
        for (int i = 0; i < length; i++) value[i] = (byte)(i + 29);
        var external = new AsnWriter(AsnEncodingRules.DER);
        external.WriteOctetString(value);
        byte[] expected = external.Encode();
        var writer = new ArrayBufferWriter<byte>(1);
        Asn1DerWriter.WriteTlv(writer, 4, value);
        Asn1DerWriter.WriteTlv(writer, 4, []);
        Assert.IsTrue(writer.WrittenSpan[..^2].SequenceEqual(expected));
        CollectionAssert.AreEqual(expected, Asn1DerWriter.EncodeOctetString(value));
        Assert.IsTrue(Asn1DerReader.TryMeasureOuterFrame(writer.WrittenSpan, expected.Length, out int size, out bool bad));
        Assert.IsFalse(bad);
        Assert.AreEqual(expected.Length, size);
        Assert.IsFalse(Asn1DerReader.TryMeasureOuterFrame(expected, size - 1, out _, out bad));
        Assert.IsTrue(bad);
        var reader = new Asn1DerReader(writer.WrittenSpan);
        Assert.IsTrue(reader.TryReadOctetString(out var data));
        Assert.IsTrue(data.SequenceEqual(value));
        Assert.AreEqual(2, reader.Remaining);
        Assert.IsTrue(reader.TryReadOctetString(out var tail));
        Assert.IsTrue(tail.IsEmpty);
        Assert.IsFalse(reader.HasData);
    }

    [TestMethod]
    [DataRow("", false)]
    [DataRow("30", false)]
    [DataRow("0401", false)]
    [DataRow("3081", false)]
    [DataRow("048201", false)]
    [DataRow("30830102", false)]
    [DataRow("3084000102", false)]
    [DataRow("30818000", false)]
    [DataRow("3080", true)]
    [DataRow("30800000", true)]
    [DataRow("3085", true)]
    [DataRow("30FF", true)]
    [DataRow("30847FFFFFFA", true)]
    [DataRow("308480000000", true)]
    [DataRow("3084FFFFFFFF", true)]
    public void TruncatedOrImpossibleLengthNeverAdvancesReader(string hex, bool malformed)
    {
        byte[] input = Convert.FromHexString(hex);
        Assert.IsFalse(Asn1DerReader.TryMeasureOuterFrame(input, int.MaxValue, out int frame, out bool bad));
        Assert.AreEqual(malformed, bad);
        Assert.AreEqual(0, frame);
        var reader = new Asn1DerReader(input);
        Assert.IsFalse(reader.TryReadTagAndValue(out byte tag, out var content));
        Assert.AreEqual((byte)0, tag);
        Assert.IsTrue(content.IsEmpty);
        Assert.IsTrue(reader.RemainingSpan.SequenceEqual(input));
        Assert.AreEqual(input.Length != 0, reader.TryPeekTag(out var first));
        Assert.AreEqual(input.FirstOrDefault(), first);
    }

    [TestMethod]
    [DataRow("048100")]
    [DataRow("048101FF")]
    [DataRow("04820001AA")]
    [DataRow("0483000080")]
    [DataRow("048400000100")]
    public void StrictDerRejectsNonMinimalLength(string prefix)
    {
        byte[] input = Convert.FromHexString(prefix);
        if (prefix == "0483000080") Array.Resize(ref input, 5 + 128);
        if (prefix == "048400000100") Array.Resize(ref input, 6 + 256);
        var external = new AsnReader(input, AsnEncodingRules.DER);
        Assert.ThrowsExactly<AsnContentException>(() => external.ReadOctetString());
        var reader = new Asn1DerReader(input);
        Assert.IsFalse(reader.TryReadOctetString(out _), $"Accepted noncanonical length {prefix}");
        Assert.AreEqual(input.Length, reader.Remaining);
    }

    [TestMethod]
    [DataRow(-1)]
    [DataRow(31)]
    [DataRow(32)]
    [DataRow(int.MaxValue)]
    public void UnsupportedContextNumberCannotAliasLowTag(int number)
    {
        byte[] input = [0xA0, 0x03, 2, 1, 6];
        var reader = new Asn1DerReader(input);
        Assert.IsFalse(reader.TryReadContextExplicit(number, out _));
        Assert.IsFalse(reader.TryReadSequence(out _));
        Assert.AreEqual(input.Length, reader.Remaining);
        Assert.IsTrue(reader.TryReadContextExplicit(0, out var inner));
        Assert.IsTrue(inner.TryReadInt32(out int version));
        Assert.AreEqual(6, version);
        Assert.IsFalse(reader.HasData);
    }

    [TestMethod]
    [DataRow(1)]
    [DataRow(63)]
    [DataRow(128)]
    [DataRow(1024)]
    public void DeepSequencesAreIterativeAndSiblingIsOutsideChild(int depth)
    {
        byte[] encoded = Asn1DerWriter.EncodeInteger(-129);
        for (int i = 0; i < depth; ++i) encoded = Asn1DerWriter.EncodeSequence(encoded);
        var root = new Asn1DerReader(Asn1DerWriter.EncodeContextExplicit(30,
            [.. encoded, .. Asn1DerWriter.EncodeInteger(42)]));
        Assert.IsTrue(root.TryReadContextExplicit(30, out var parent));
        Assert.IsTrue(parent.TryReadSequence(out var node));
        Assert.IsTrue(parent.TryReadInt32(out int sibling));
        Assert.AreEqual(42, sibling);
        Assert.IsFalse(parent.HasData);
        for (int i = 1; i < depth; ++i)
        {
            Assert.IsTrue(node.TryReadSequence(out var next));
            Assert.IsFalse(node.HasData);
            node = next;
        }
        Assert.IsTrue(node.TryReadInt32(out int leaf));
        Assert.AreEqual(-129, leaf);
        Assert.IsFalse(node.HasData);
    }
}

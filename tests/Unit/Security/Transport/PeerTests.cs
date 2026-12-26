using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using HvRDP.Transport;

namespace HvRDP.Tests.TransportSecurity;

[TestClass]
public sealed class PeerTests
{
    private const int Local = 52917;
    private const uint Owner = 421;
    private const uint Loop = 0x0100007F;

    private static uint[] Row(bool server)
    {
        uint local = BinaryPrimitives.ReverseEndianness((ushort)Local);
        uint remote = BinaryPrimitives.ReverseEndianness((ushort)HvRdpLimits.VmConnectPort);
        return server ? [5, Loop, remote, Loop, local, Owner] :
            [5, Loop, local, Loop, remote, (uint)Environment.ProcessId];
    }

    private static byte[] Table(params uint[][] rows)
    {
        uint[] fields = [(uint)rows.Length, .. rows.SelectMany(r => r)];
        return MemoryMarshal.AsBytes(fields.AsSpan()).ToArray();
    }

    private static HvRdpProtocolException RejectSnapshot(Func<byte[]> read)
    {
        var ex = Assert.ThrowsExactly<HvRdpProtocolException>(() => VmmsPeerVerifier.VerifySnapshots(Local, Owner, read));
        Assert.AreEqual(HvRdpErrorCode.VmmsVerificationFailed, ex.ErrorCode);
        return ex;
    }

    [TestMethod]
    [DataRow(1)]
    [DataRow(2)]
    [DataRow(3)]
    [DataRow(4)]
    public void ReverseRowCanAppearThroughFourthRead(int visible)
    {
        int reads = 0;
        uint[] noise = Row(true);
        noise[1] = 0;
        noise[5] = 0;
        VmmsPeerVerifier.VerifySnapshots(Local, Owner, () => ++reads == visible
            ? Table(noise, Row(true), Row(false)) : Table(noise, Row(false)));
        Assert.AreEqual(visible, reads);
    }

    [TestMethod]
    [DataRow(0, 2)]
    [DataRow(1, 0)]
    [DataRow(2, 0)]
    [DataRow(3, 0)]
    [DataRow(4, 0)]
    public void WrongStateAddressOrPortCannotSupplyMissingReverseRow(int field, int value)
    {
        var reverse = Row(true);
        reverse[field] = (uint)value;
        int reads = 0;
        RejectSnapshot(() => { reads++; return Table(Row(false), reverse); });
        Assert.AreEqual(4, reads);
    }

    [TestMethod]
    [DataRow(false, 1)]
    [DataRow(true, 1)]
    [DataRow(false, 3)]
    [DataRow(true, 4)]
    public void ConflictAfterAnApparentlyValidPairStopsImmediately(bool server, int conflictAt)
    {
        uint[] conflict = Row(server);
        conflict[5]++;
        int reads = 0;
        var ex = RejectSnapshot(() => ++reads == conflictAt
            ? Table(Row(false), Row(true), conflict) : Table(Row(false)));
        Assert.AreEqual(conflictAt, reads);
        StringAssert.Contains(ex.Message, server ? "VMMS owner" : "client owner");
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(1)]
    [DataRow(2)]
    [DataRow(3)]
    public void CannotCarryForwardClientRowFromEarlierSnapshot(int clientOnlyReads)
    {
        int reads = 0;
        RejectSnapshot(() => Table(Row(++reads > clientOnlyReads)));
        Assert.AreEqual(clientOnlyReads + 1, reads);
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(1)]
    [DataRow(3)]
    [DataRow(4)]
    [DataRow(27)]
    [DataRow(28)]
    [DataRow(51)]
    public void PartialCountAndPartialRowsAreFatalBeforeRetry(int length)
    {
        byte[] partial = Table(Row(true), Row(false))[..length];
        int reads = 0;
        var ex = RejectSnapshot(() => { reads++; return partial; });
        Assert.AreEqual(1, reads);
        StringAssert.Contains(ex.Message, length < 4 ? "empty" : "Truncated");
    }

    [TestMethod]
    [DataRow(0u)]
    [DataRow(1u)]
    [DataRow(3u)]
    [DataRow(uint.MaxValue)]
    public void DeclaredRowCountControlsAccessToTrailingStorage(uint count)
    {
        byte[] table = Table(Row(false), Row(true));
        BinaryPrimitives.WriteUInt32LittleEndian(table, count);
        int reads = 0;
        RejectSnapshot(() => { reads++; return table; });
        Assert.AreEqual(count == 1 ? 4 : 1, reads);
    }

    [TestMethod]
    [DataRow("other.exe")]
    [DataRow("vmms.exe.bak")]
    [DataRow(@"nested\vmms.exe")]
    [DataRow(@"..\vmms.exe")]
    public void UnexpectedImagePathIsRejectedWithoutProcessQueries(string relative)
    {
        string image = Path.Combine(Environment.SystemDirectory, relative);
        var ex = Assert.ThrowsExactly<HvRdpProtocolException>(() => OfflineSource.VerifyImage(image, Owner));
        Assert.AreEqual(HvRdpErrorCode.VmmsVerificationFailed, ex.ErrorCode);
        StringAssert.Contains(ex.Message, image);
    }

    [TestMethod]
    public void ImageComparisonNormalizesPathAndCase()
    {
        OfflineSource.VerifyImage(Path.Combine(Environment.SystemDirectory, ".", "VMMS.EXE"), Owner);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void PreconnectionIncludesOneUtf16TerminatorAndExactLength(bool enhanced)
    {
        const string id = "12345678-9abc-def0-1234-abcd98765432";
        byte[] data = VmConnectTransport.BuildPreconnectionPduV2(Guid.Parse(id), enhanced);
        string expected = id + (enhanced ? ";EnhancedMode=1" : "") + '\0';
        Assert.AreEqual(18 + 2 * expected.Length, data.Length);
        Assert.AreEqual(data.Length, BinaryPrimitives.ReadInt32LittleEndian(data));
        Assert.AreEqual("000000000200000000000000", Convert.ToHexString(data.AsSpan(4, 12)));
        Assert.AreEqual(expected.Length, (int)BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(16)));
        Assert.AreEqual(expected, Encoding.Unicode.GetString(data, 18, data.Length - 18));
    }

    [TestMethod]
    public void NoPreconnectionForEmptyId()
    {
        var ex = Assert.ThrowsExactly<ArgumentException>(() => VmConnectTransport.BuildPreconnectionPduV2(Guid.Empty, false));
        Assert.AreEqual("vmId", ex.ParamName);
    }
}

using System.Buffers.Binary;
using HvRDP.Protocol;
using HvRDP.Transport;
using static HvRDP.Tests.TransportSecurity.OfflineIo;

namespace HvRDP.Tests.TransportSecurity;

[TestClass]
public sealed class FrameReadTests
{
    private static byte[] Frame(int header, int length)
    {
        byte[] data = new byte[length];
        for (int i = header; i < length; ++i) data[i] = (byte)(i * 37 + 13);
        switch (header)
        {
            case 4:
                data[0] = 3;
                BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(2), (ushort)length);
                break;
            case 3:
                data[0] = 0xC0;
                BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(1), (ushort)(0x8000 | length));
                break;
            case 2:
                data[1] = (byte)length;
                break;
        }
        return data;
    }

    [TestMethod]
    [DataRow(4, 4, 1)]
    [DataRow(4, 5, 7)]
    [DataRow(4, 255, 1)]
    [DataRow(4, 256, 7)]
    [DataRow(4, 32767, 1)]
    [DataRow(4, 32768, 7)]
    [DataRow(4, 49152, 1)]
    [DataRow(4, 49153, 7)]
    [DataRow(4, 65535, 1)]
    [DataRow(4, 65535, 7)]
    [DataRow(2, 2, 1)]
    [DataRow(2, 3, 7)]
    [DataRow(2, 127, 1)]
    [DataRow(3, 3, 1)]
    [DataRow(3, 128, 7)]
    [DataRow(3, 255, 1)]
    [DataRow(3, 256, 7)]
    [DataRow(3, 32767, 1)]
    [DataRow(3, 32767, 7)]
    public async Task FragmentedFrameStopsExactlyBeforeNextHeader(int header, int length, int step)
    {
        byte[] expected = Frame(header, length);
        byte[] next = header == 4 ? Frame(2, 7) : Frame(4, 8);
        using var wire = new FragmentStream([.. expected, .. next], step);
        var transport = new VmConnectTransport(wire, wire);
        try
        {
            var reader = new TransportReadBuffer();
            var (info, frame) = await reader.ReadFrameAsync(transport, default).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.AreEqual(header == 4 ? FramedPduKind.Tpkt : FramedPduKind.FastPath, info.Kind);
            Assert.AreEqual(header, info.HeaderLength);
            Assert.AreEqual(length, info.TotalLength);
            Assert.AreEqual(expected[0], info.FirstByte);
            Assert.IsTrue(frame.Span.SequenceEqual(expected));
            Assert.IsTrue(wire.Reads >= (length + step - 1) / step);
            var tail = await reader.ReadNextPduAsync(transport, header != 4, default).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.IsTrue(tail.Span.SequenceEqual(next));
            Assert.AreEqual(0, reader.UnreadByteCount);
            var eof = await reader.TryReadNextFramedPduOrEofAsync(transport, default).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.IsTrue(eof.Frame.IsEmpty);
            Assert.AreEqual(default, eof.Header);
        }
        finally { await Close(transport); }
    }

    [TestMethod]
    [DataRow(65535, 4)]
    [DataRow(65534, 3)]
    [DataRow(49152, 4)]
    [DataRow(32768, 4)]
    public async Task CompactionRetainsPartialSecondFrameAndThirdFrame(int firstLength, int secondHeader)
    {
        var a = Frame(4, firstLength);
        var b = Frame(secondHeader, secondHeader == 3 ? 32767 : 65535);
        var c = Frame(2, 9);
        using var wire = new FragmentStream([.. a, .. b, .. c], 65536);
        var transport = new VmConnectTransport(wire, wire);
        try
        {
            var reader = new TransportReadBuffer();
            foreach (byte[] expected in new[] { a, b, c })
            {
                var pdu = await reader.ReadNextPduAsync(transport, false, default).WaitAsync(TimeSpan.FromSeconds(5));
                Assert.IsTrue(pdu.Span.SequenceEqual(expected));
                if (expected == a) Assert.AreEqual(65536 - firstLength, reader.UnreadByteCount);
            }
            Assert.AreEqual(0, reader.UnreadByteCount);
        }
        finally { await Close(transport); }
    }

    [TestMethod]
    [DataRow("03")]
    [DataRow("0300")]
    [DataRow("0300FF")]
    [DataRow("03000005")]
    [DataRow("0300800001")]
    [DataRow("0300FFFF010203")]
    [DataRow("00")]
    [DataRow("0003")]
    [DataRow("0080")]
    [DataRow("00FFFF01")]
    [DataRow("C0800512")]
    public async Task PartialInputNeedsMoreUntilEofThenFails(string hex)
    {
        byte[] bytes = Convert.FromHexString(hex);
        Assert.IsFalse(TpktFastPathFramer.TryInspectFrame(bytes, out var header, out var error, out var message));
        Assert.AreEqual(HvRdpErrorCode.None, error);
        Assert.IsNull(message);
        Assert.AreEqual(default, header);
        using var wire = new FragmentStream(bytes, 1);
        var transport = new VmConnectTransport(wire, wire);
        try
        {
            var reader = new TransportReadBuffer();
            var ex = await Reject(reader.TryReadNextFramedPduOrEofAsync(transport, default)).WaitAsync(TimeSpan.FromSeconds(5));
            StringAssert.Contains(ex.Message, "mid-PDU");
            Assert.AreEqual(bytes.Length, reader.UnreadByteCount);
        }
        finally { await Close(transport); }
    }

    [TestMethod]
    [DataRow("03000000")]
    [DataRow("03000001")]
    [DataRow("03000002")]
    [DataRow("03000003")]
    [DataRow("0000")]
    [DataRow("0001")]
    [DataRow("008000")]
    [DataRow("008001")]
    [DataRow("C08002")]
    [DataRow("0104")]
    [DataRow("0204")]
    [DataRow("FF04")]
    public async Task FatalHeaderDoesNotReadAgain(string hex)
    {
        byte[] bytes = Convert.FromHexString(hex);
        Assert.IsFalse(TpktFastPathFramer.TryInspectFrame(bytes, out _, out var error, out var message));
        Assert.AreEqual(HvRdpErrorCode.ProtocolViolation, error);
        Assert.IsFalse(string.IsNullOrEmpty(message));
        using var wire = new FragmentStream(bytes, 1, stallAtEnd: true);
        var transport = new VmConnectTransport(wire, wire);
        try
        {
            var ex = await Reject(new TransportReadBuffer().ReadNextFramedPduAsync(transport, default))
                .WaitAsync(TimeSpan.FromSeconds(5));
            Assert.AreEqual(message, ex.Message);
            Assert.IsFalse(wire.Blocked.Task.IsCompleted);
        }
        finally { await Close(transport); }
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("0002")]
    [DataRow("008003")]
    public async Task RequiredHandshakeTpktRejectsEofAndBothFastHeaders(string hex)
    {
        using var wire = new FragmentStream(Convert.FromHexString(hex), 1);
        var transport = new VmConnectTransport(wire, wire);
        try
        {
            var ex = await Reject(new TransportReadBuffer().ReadNextPduAsync(transport, true, default))
                .WaitAsync(TimeSpan.FromSeconds(5));
            StringAssert.Contains(ex.Message, hex.Length == 0 ? "closed" : "FastPath");
        }
        finally { await Close(transport); }
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("030000")]
    [DataRow("0080")]
    [DataRow("000512")]
    public async Task CancellationStopsSilentReadWithoutDiscardingPrefix(string hex)
    {
        using var wire = new FragmentStream(Convert.FromHexString(hex), 1, true);
        using var stop = new CancellationTokenSource();
        var transport = new VmConnectTransport(wire, wire);
        try
        {
            var reader = new TransportReadBuffer();
            var pending = reader.ReadNextFramedPduAsync(transport, stop.Token);
            await wire.Blocked.Task.WaitAsync(TimeSpan.FromSeconds(5));
            stop.Cancel();
            var ex = await Fails<OperationCanceledException>(pending).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.AreEqual(stop.Token, ex.CancellationToken);
            Assert.AreEqual(hex.Length / 2, reader.UnreadByteCount);
        }
        finally { await Close(transport); }
    }

    [TestMethod]
    [DataRow(-1)]
    [DataRow(0)]
    [DataRow(3)]
    [DataRow(65536)]
    [DataRow(int.MaxValue)]
    public void InvalidTpktLengthLeavesDestinationIntact(int length)
    {
        byte[] target = [1, 2, 3, 4];
        var ex = Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => TpktFastPathFramer.WriteTpktHeader(target, length));
        Assert.AreEqual("totalLength", ex.ParamName);
        Assert.AreEqual("01020304", Convert.ToHexString(target));
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(32760)]
    [DataRow(32761)]
    [DataRow(65528)]
    public void X224HeaderCountsItsOwnSevenBytes(int payloadLength)
    {
        byte[] payload = new byte[payloadLength];
        Array.Fill(payload, (byte)0xEA);
        var frame = TpktFastPathFramer.WrapX224DataTpkt(payload);
        Assert.AreEqual($"0300{payloadLength + 7:X4}02F080", Convert.ToHexString(frame.AsSpan(0, 7)));
        Assert.IsTrue(TpktFastPathFramer.TryUnwrapX224DataTpkt(frame, out var body));
        Assert.IsTrue(body.SequenceEqual(payload));
    }

    [TestMethod]
    public void X224RejectsFirstLengthThatWouldWrap()
    {
        var ex = Assert.ThrowsExactly<HvRdpProtocolException>(() => TpktFastPathFramer.WrapX224DataTpkt(new byte[65529]));
        Assert.AreEqual(HvRdpErrorCode.QuotaExceeded, ex.ErrorCode);
    }
}

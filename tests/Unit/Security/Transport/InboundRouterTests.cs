using System.Buffers.Binary;
using HvRDP.Protocol;
using HvRDP.Transport;
using static HvRDP.Tests.TransportSecurity.OfflineIo;

namespace HvRDP.Tests.TransportSecurity;

[TestClass]
public sealed class InboundRouterTests
{
    private static byte[] Indication(ushort id, byte[] payload)
    {
        var data = McsSession.BuildSendDataRequestTpkt(1007, id, payload);
        data[7] = (byte)((int)McsDomainPduType.SendDataIndication << 2);
        return data;
    }

    private static byte[] Disconnect => TpktFastPathFramer.WrapX224DataTpkt([0x21, 0x80]);

    private static InboundRouter Router(ConnectionRun run) =>
        new(run, _ => null, () => Assert.Fail("Unexpected dispatcher signal."));

    [TestMethod]
    [DataRow(1, false)]
    [DataRow(7, false)]
    [DataRow(65536, false)]
    [DataRow(1, true)]
    [DataRow(7, true)]
    public async Task MixedFramesPreserveOrderAndReplyOnceOnMessageChannel(int step, bool encrypted)
    {
        var peer = encrypted ? PacketSecurityTests.Layer(true) : null;
        byte[] Fast(byte[] update) => peer is null
            ? [0, (byte)(update.Length + 2), .. update] : peer.WrapFastPathInput(1, update);
        byte[] hidden = Fast([5, 0, 0]);
        byte[] request = [6, 0, 0xAB, 0xCD, 1, 0];
        byte[] message = Indication(1005, peer is null ? [0, 0x10, 0, 0, .. request] :
            peer.WrapSlowPathPayload(SecurityHeader.SecAutodetectReq, request));
        byte[] deactivate = [6, 0, 0x16, 0, 0xEA, 3];
        byte[] slow = Indication(1003, peer?.WrapSlowPathPayload(0, deactivate) ?? deactivate);
        byte[] position = Fast([8, 4, 0, 0x34, 0x12, 0xFF, 0x7F]);
        using var wire = new FragmentStream([.. hidden, .. message, .. slow, .. position, .. Disconnect], step);
        var run = Open(wire, wire);
        run.Security = encrypted ? PacketSecurityTests.Layer(false) : null;
        run.InputFlags = 1;
        try
        {
            var updates = new UpdateLog();
            Assert.IsFalse(await Router(run).ReceiveAsync(updates).WaitAsync(TimeSpan.FromSeconds(5)));
            CollectionAssert.AreEqual(new[] { "hidden", "reset", "4660,32767" }, updates.Events);
            Assert.AreEqual(0, run.InputFlags);
            Assert.AreEqual(0, run.Reader.UnreadByteCount);
            byte[] response = wire.ToArray();
            Assert.AreEqual(response.Length, (int)BinaryPrimitives.ReadUInt16BigEndian(response.AsSpan(2)));
            Assert.AreEqual(run.MessageId, BinaryPrimitives.ReadUInt16BigEndian(response.AsSpan(10)));
            ReadOnlySpan<byte> body = response.AsSpan(14);
            if (peer is not null)
            {
                Assert.IsTrue(peer.TryUnwrapSlowPathPayload(ref body, true, out var flags));
                Assert.AreNotEqual(0, flags & SecurityHeader.SecAutodetectRsp);
            }
            else
            {
                Assert.AreEqual((uint)SecurityHeader.SecAutodetectRsp, BinaryPrimitives.ReadUInt32LittleEndian(body));
                body = body[4..];
            }
            Assert.AreEqual("0601ABCD0000", Convert.ToHexString(body));
        }
        finally { await Close(run); }
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(false, true)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public async Task DisconnectAndCleanEofAreFatalOnlyDuringActivation(bool activating, bool disconnect)
    {
        using var wire = new FragmentStream(disconnect ? Disconnect : [], 1);
        var run = Open(wire, wire);
        try
        {
            var router = Router(run);
            var log = new UpdateLog();
            if (activating)
            {
                var ex = await Reject(router.WaitForDemandActiveAsync(log, default)).WaitAsync(TimeSpan.FromSeconds(5));
                StringAssert.Contains(ex.Message, disconnect ? "reason=3" : "closed");
            }
            else Assert.IsFalse(await router.ReceiveAsync(log).WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.IsEmpty(log.Events);
            Assert.AreEqual(0L, wire.Length);
        }
        finally { await Close(run); }
    }

    [TestMethod]
    [DataRow("03000004", "Malformed MCS")]
    [DataRow("0300000802F08068", "Malformed MCS")]
    [DataRow("0300000E02F08068000603EB7001", "Malformed MCS")]
    [DataRow("0300000F02F08068000603EB700100", "Malformed Slow-Path")]
    [DataRow("0300001002F08068000603ED70020010", "Malformed Auto-Detect")]
    [DataRow("0005080400", "exceeds remaining")]
    [DataRow("0005850000", "compressed FastPath")]
    public async Task MalformedInputIsRejectedBeforeDispatch(string hex, string detail)
    {
        using var wire = new FragmentStream(Convert.FromHexString(hex), 1, true);
        var run = Open(wire, wire);
        try
        {
            var updates = new UpdateLog();
            var ex = await Reject(Router(run).ReceiveAsync(updates)).WaitAsync(TimeSpan.FromSeconds(5));
            StringAssert.Contains(ex.Message, detail);
            Assert.IsEmpty(updates.Events);
            Assert.IsFalse(wire.Blocked.Task.IsCompleted);
            Assert.AreEqual(0L, wire.Length);
        }
        finally { await Close(run); }
    }

    [TestMethod]
    [DataRow(false, "8005050000")]
    [DataRow(true, "C005050000")]
    [DataRow(true, "0005050000")]
    [DataRow(true, "4005050000")]
    public async Task InconsistentProtectionCannotReachUpdateSink(bool protectedSession, string frame)
    {
        using var wire = new FragmentStream(Convert.FromHexString(frame), 7);
        var run = Open(wire, wire);
        run.Security = protectedSession ? PacketSecurityTests.Layer(false) : null;
        try
        {
            var updates = new UpdateLog();
            HvRdpProtocolException? rejected = null;
            try { await Router(run).ReceiveAsync(updates).WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (HvRdpProtocolException error) { rejected = error; }
            Assert.IsEmpty(updates.Events, "An update reached the sink before validation.");
            Assert.IsNotNull(rejected);
            Assert.AreEqual(HvRdpErrorCode.SecurityLayerFailed, rejected.ErrorCode);
        }
        finally { await Close(run); }
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("030000")]
    [DataRow("0080")]
    public async Task DisposingRunCancelsStalledReaderAndPreservesPartialCount(string prefix)
    {
        using var wire = new FragmentStream(Convert.FromHexString(prefix), 1, true);
        var run = Open(wire, wire);
        try
        {
            var token = run.Lifetime.Token;
            var pending = Router(run).ReceiveAsync(new UpdateLog());
            await wire.Blocked.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Close(run);
            var ex = await Fails<OperationCanceledException>(pending).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.AreEqual(token, ex.CancellationToken);
            Assert.IsTrue(token.IsCancellationRequested);
            Assert.AreEqual(prefix.Length / 2, run.Reader.UnreadByteCount);
        }
        finally { await Close(run); }
    }
}

using System.Runtime.CompilerServices;
using HvRDP.Protocol;
using HvRDP.Transport;
using static HvRDP.Tests.ProtocolActivation.Packets;

namespace HvRDP.Tests.ProtocolActivation;

[TestClass]
public sealed class SessionEventTests
{
    // Drain deterministically between two notifications, or once at the end of a batch.
    // This is the same callback drain invoked by RunDispatcherLoopAsync.
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "DrainPendingCallbacksOutsideLocks")]
    private static extern void Drain(SessionRuntime runtime);

    private static byte[] Saved(uint info) => Data(0x26, Le32(info));
    private static byte[] Error(uint code) => Data(0x2F, Le32(code));

    [TestMethod]
    [DataRow(0u, 1)]
    [DataRow(1u, 1)]
    [DataRow(2u, 1)]
    [DataRow(3u, 0)]
    [DataRow(4u, 0)]
    [DataRow(uint.MaxValue, 0)]
    public async Task LoginNotificationMatchesInfoTypeAndDrainsOnce(uint info, int count)
    {
        byte[] body = Saved(info);
        Assert.IsTrue(RdpActivationAndPdu.TryParseSlowPathIoPayload(body, false, null, out _, out var pdu));
        Assert.AreEqual(SlowPathDataPduKind.SaveSessionInfo, pdu.Kind);
        Assert.AreEqual(info, pdu.SaveSessionInfoType);
        await using var link = new MemoryConnection([.. Indication(body), .. Disconnect()]);
        var runtime = link.Session.Runtime;
        runtime.OnConnectedInternal(new(true, true, true, 2));
        int fired = 0;
        link.Session.LoginCompleted += () => fired++;
        Assert.IsFalse(await link.Router.ReceiveAsync(link).WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.AreEqual(count, link.Run.LoginPending);
        Drain(runtime);
        Drain(runtime);
        Assert.AreEqual(count, fired);
        Assert.AreEqual(0, link.Run.LoginPending);
    }

    [TestMethod]
    [DataRow(false, 0u, 0u)]
    [DataRow(false, 1u, 2u)]
    [DataRow(true, 2u, 2u)]
    [DataRow(true, 0u, 1u)]
    public async Task SameLoginIsIdempotentAcrossDispatchBoundaries(bool immediate, uint first, uint second)
    {
        byte[] wire = [.. Indication(Saved(first)), .. Indication(Saved(second)), .. Disconnect()];
        await using var link = new MemoryConnection(wire);
        var runtime = link.Session.Runtime;
        runtime.OnConnectedInternal(new(true, true, true, 2));
        int fired = 0;
        link.Session.LoginCompleted += () => fired++;
        var router = new InboundRouter(link.Run, _ => null, () =>
        {
            if (immediate) Drain(runtime);
        });
        Assert.IsFalse(await router.ReceiveAsync(link).WaitAsync(TimeSpan.FromSeconds(5)));
        Drain(runtime);
        Assert.AreEqual(1, fired, "Two notifications for the same uninterrupted login should publish one event.");
        Assert.AreEqual(0, link.Run.LoginPending);
    }

    [TestMethod]
    [DataRow(0x26, 0)]
    [DataRow(0x26, 3)]
    [DataRow(0x2F, 0)]
    [DataRow(0x2F, 3)]
    public void IncompleteValueCannotBorrowBytesFromFollowingPdu(int type, int size)
    {
        byte[] batch = [.. Data((byte)type, new byte[size]), .. Saved(1)];
        Assert.IsFalse(RdpActivationAndPdu.TryParseSlowPathIoPayload(batch, false, null, out _, out var result));
        Assert.AreEqual(default, result);
    }

    [TestMethod]
    [DataRow(0u, 0)]
    [DataRow(0x00010005u, 1)]
    [DataRow(0x0000112Fu, 2)]
    [DataRow(uint.MaxValue, 3)]
    public async Task BeforeDemandDisconnectPreservesReasonAndLastError(uint code, int reason)
    {
        byte[] wire = [.. Indication(Error(code)), .. Disconnect(reason), .. Indication(Demand())];
        await using var link = new MemoryConnection(wire);
        var ex = await Assert.ThrowsExactlyAsync<HvRdpProtocolException>(
            () => link.Router.WaitForDemandActiveAsync(link, CancellationToken.None)).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(HvRdpErrorCode.ProtocolViolation, ex.ErrorCode);
        StringAssert.Contains(ex.Message, $"reason={reason}");
        Assert.AreEqual(code, link.Run.LastError);
        Assert.AreEqual(Indication(Demand()).Length, link.Run.Reader.UnreadByteCount);
    }

    [TestMethod]
    [DataRow(0u, false)]
    [DataRow(1u, false)]
    [DataRow(0x112Eu, false)]
    [DataRow(0x112Fu, true)]
    [DataRow(0x1130u, false)]
    [DataRow(0x10005u, false)]
    [DataRow(0x1112Fu, false)]
    [DataRow(uint.MaxValue, false)]
    public async Task OnlineDisconnectStopsBeforeSubsequentError(uint code, bool graphics)
    {
        byte[] tail = Indication(Error(0xAA55AA55));
        await using var link = new MemoryConnection([.. Indication(Error(code)), .. Disconnect(3), .. tail]);
        Assert.AreEqual(graphics, await link.Router.ReceiveAsync(link).WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.AreEqual(code, link.Run.LastError);
        Assert.AreEqual(tail.Length, link.Run.Reader.UnreadByteCount);
    }

    [TestMethod]
    [DataRow(0u, 0x10005u, 0x10005u)]
    [DataRow(0x10005u, 0u, 0x10005u)]
    [DataRow(1u, 0x112Fu, 0x112Fu)]
    [DataRow(0x112Fu, 1u, 1u)]
    public async Task SteadyStatePublishesLastNonzeroSubcodeExactlyOnce(uint first, uint last, uint expected)
    {
        using var input = new MemoryStream([.. Indication([.. Error(first), .. Error(last)]), .. Disconnect(2)]);
        using var output = new MemoryStream();
        var session = new HvRdpSession(Options());
        try
        {
            var events = new List<HvRdpDisconnectInfo>();
            session.Disconnected += events.Add;
            var result = await session.Runtime.RunSteadyStateForTestingAsync(
                input, output, User, Io, 0, Share, new ushort[] { 1004 }).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.AreEqual(HvRdpErrorCode.None, result.ErrorCode);
            Assert.AreEqual(expected, result.NativeSubCode);
            Assert.IsFalse(result.CancelledByCaller);
            Assert.HasCount(1, events);
            Assert.AreEqual(result, events[0]);
        }
        finally { await session.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)); }
    }
}

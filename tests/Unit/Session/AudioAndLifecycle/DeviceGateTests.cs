using HvRDP.Channels;

namespace HvRDP.Tests.AudioAndLifecycle;

[TestClass]
public sealed class DeviceGateTests
{
    private static readonly byte[] Announce = Convert.FromHexString("72446E4901000C0078563412");
    private static readonly byte[] Confirm = Convert.FromHexString("7244434301000C0078563412");
    private static readonly byte[] Caps = Convert.FromHexString("72445053010000000100080002000000");
    private static readonly byte[] EmptyList = Convert.FromHexString("7244414400000000");

    private readonly List<byte[]> _sent = [];
    private readonly RdpdrAudioGateChannel _gate;

    public DeviceGateTests()
    {
        var mux = new StaticChannelMux((id, chunk) =>
        {
            Assert.AreEqual((ushort)1006, id);
            _sent.Add(chunk[8..]);
        });
        _gate = new(mux);
        mux.Register(_gate);
        mux.BindServerChannelIds([1006]);
    }

    private void Complete()
    {
        _gate.OnDataReceived(Confirm);
        _gate.OnDataReceived(Confirm);
        Assert.HasCount(4, _sent);
        CollectionAssert.AreEqual(Confirm, _sent[0]);
        CollectionAssert.AreEqual(Convert.FromHexString("72444E4301000000000000000C000000480076005200440050000000"), _sent[1]);
        byte[] expectedCaps = new byte[52];
        Convert.FromHexString("724450430100000001002C0002000000").CopyTo(expectedCaps, 0);
        CollectionAssert.AreEqual(expectedCaps, _sent[2]);
        CollectionAssert.AreEqual(EmptyList, _sent[3]);
    }

    [TestMethod]
    [DataRow(false, 0)]
    [DataRow(false, 1)]
    [DataRow(false, 3)]
    [DataRow(false, 4)]
    [DataRow(false, 5)]
    [DataRow(false, 7)]
    [DataRow(false, 8)]
    [DataRow(false, 11)]
    [DataRow(false, 13)]
    [DataRow(true, 3)]
    [DataRow(true, 4)]
    [DataRow(true, 5)]
    [DataRow(true, 7)]
    [DataRow(true, 8)]
    [DataRow(true, 11)]
    [DataRow(true, 13)]
    public void PartialOrOverlongIdentityCannotAdvanceOrPoisonHandshake(bool atConfirm, int length)
    {
        if (atConfirm)
        {
            _gate.OnDataReceived(Announce);
            _gate.OnDataReceived(Caps);
        }
        byte[] bad = [.. (atConfirm ? Confirm : Announce), 0];
        _gate.OnDataReceived(bad[..length]);
        Assert.HasCount(atConfirm ? 3 : 0, _sent);
        if (!atConfirm)
        {
            _gate.OnDataReceived(Announce);
            _gate.OnDataReceived(Caps);
        }
        Complete();
    }

    [TestMethod]
    [DataRow("72445053010000")]
    [DataRow("7244505300000000")]
    [DataRow("724450530100000001000800020000")]
    [DataRow("72445053010000000100070002000000")]
    [DataRow("72445053010000000100090002000000")]
    [DataRow("72445053020000000100080002000000")]
    [DataRow("7244505301000000010008000200000000")]
    public void MalformedCapabilitySetsLeaveIdentityUnconfirmed(string packet)
    {
        _gate.OnDataReceived(Announce);
        _gate.OnDataReceived(Convert.FromHexString(packet));
        _gate.OnDataReceived(Confirm);
        Assert.HasCount(2, _sent);
        _gate.OnDataReceived(Caps);
        Complete();
    }

    [TestMethod]
    [DataRow("72445249FFFFFFFFFFFFFFFF")]
    [DataRow("7244414401000000")]
    [DataRow("7244434301000C0078563413")]
    [DataRow("7244434302000C0078563412")]
    [DataRow("0000434301000C0078563412")]
    public void UnrelatedTrafficNeverPublishesDevicesOrCompletesIdentity(string packet)
    {
        byte[] noise = Convert.FromHexString(packet);
        _gate.OnDataReceived(noise);
        _gate.OnDataReceived(Announce);
        _gate.OnDataReceived(noise);
        _gate.OnDataReceived(Caps);
        _gate.OnDataReceived(noise);
        Assert.HasCount(3, _sent);
        Complete();
        _gate.OnDataReceived(noise);
        Assert.HasCount(4, _sent);
    }

    [TestMethod]
    public void DisconnectInvalidatesPendingConfirmEvenWhenIdIsReused()
    {
        _gate.OnDataReceived(Announce);
        _gate.OnDataReceived(Caps);
        _gate.OnDisconnected();
        _sent.Clear();
        _gate.OnDataReceived(Announce);
        _gate.OnConnected(1006);
        _gate.OnDataReceived(Confirm);
        Assert.IsEmpty(_sent);
        _gate.OnDataReceived(Announce);
        _gate.OnDataReceived(Caps);
        Complete();
    }
}

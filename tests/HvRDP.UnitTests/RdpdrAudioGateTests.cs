using System.Buffers.Binary;
using HvRDP.Channels;
using HvRDP.Protocol;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace HvRDP.UnitTests;

[TestClass]
public sealed class RdpdrAudioGateTests
{
    private static byte[] ServerCaps()
    {
        byte[] pdu = new byte[52];
        Convert.FromHexString("724450530100000001002C0002000000").CopyTo(pdu, 0);
        return pdu;
    }

    [TestMethod]
    [DataRow(0, 5)]
    [DataRow(5, 5)]
    [DataRow(10, 10)]
    [DataRow(13, 13)]
    [DataRow(65535, 13)]
    public void CoreHandshakeAnnouncesNoDevices(int minor, int negotiated)
    {
        var sent = new List<byte[]>();
        var mux = new StaticChannelMux((id, chunk) =>
        {
            Assert.AreEqual((ushort)1006, id);
            sent.Add(chunk[8..]);
        });
        var gate = new RdpdrAudioGateChannel(mux);
        Assert.AreEqual("rdpdr", gate.Name);
        Assert.AreEqual(GccConference.ChannelOptionInitialized | GccConference.ChannelOptionEncryptRdp |
            GccConference.ChannelOptionCompressRdp, gate.Options);
        mux.Register(gate);
        mux.BindServerChannelIds([1006]);
        byte[] announce = Convert.FromHexString("72446E49010000007856CDAB");
        BinaryPrimitives.WriteUInt16LittleEndian(announce.AsSpan(6), (ushort)minor);
        gate.OnDataReceived(announce);
        Assert.AreEqual(2, sent.Count);
        byte[] confirm = Convert.FromHexString("72444343010000007856CDAB");
        BinaryPrimitives.WriteUInt16LittleEndian(confirm.AsSpan(6), (ushort)negotiated);
        CollectionAssert.AreEqual(confirm, sent[0]);
        CollectionAssert.AreEqual(Convert.FromHexString("72444E4301000000000000000C000000480076005200440050000000"), sent[1]);
        gate.OnDataReceived(ServerCaps());
        Assert.AreEqual(3, sent.Count);
        byte[] caps = ServerCaps();
        caps[3] = 0x43;
        CollectionAssert.AreEqual(caps, sent[2]);
        gate.OnDataReceived(confirm);
        Assert.AreEqual(4, sent.Count);
        CollectionAssert.AreEqual(Convert.FromHexString("7244414400000000"), sent[3]);
        gate.OnDataReceived(confirm);
        gate.OnDataReceived(announce);
        gate.OnDataReceived(ServerCaps());
        gate.OnDataReceived(Convert.FromHexString("72445249FFFFFFFFFFFFFFFF"));
        Assert.AreEqual(4, sent.Count);
    }

    [TestMethod]
    public void ReannounceAfterLogonNegotiatesNewClientIdWithoutDevices()
    {
        var sent = new List<byte[]>();
        var mux = new StaticChannelMux((id, chunk) =>
        {
            Assert.AreEqual((ushort)1004, id);
            sent.Add(chunk[8..]);
        });
        var gate = new RdpdrAudioGateChannel(mux);
        mux.Register(gate);
        mux.BindServerChannelIds([1004]);
        byte[] initial = Convert.FromHexString("72446E4901000C0002000000");
        byte[] resumed = Convert.FromHexString("72446E4901000C0001000000");
        byte[] oldConfirm = Convert.FromHexString("7244434301000C0002000000");
        byte[] newConfirm = Convert.FromHexString("7244434301000C0001000000");
        gate.OnDataReceived(initial);
        gate.OnDataReceived(resumed); // An incomplete exchange cannot be replaced.
        gate.OnDataReceived(ServerCaps());
        gate.OnDataReceived(oldConfirm);
        gate.OnDataReceived(oldConfirm);
        gate.OnDataReceived(initial);
        gate.OnDataReceived(resumed.AsSpan(0, 11));
        gate.OnDataReceived(Convert.FromHexString("72446E4902000C0001000000"));
        Assert.AreEqual(4, sent.Count);

        gate.OnDataReceived(resumed);
        gate.OnDataReceived(resumed);
        Assert.AreEqual(6, sent.Count);
        CollectionAssert.AreEqual(newConfirm, sent[4]);
        CollectionAssert.AreEqual(sent[1], sent[5]);
        gate.OnDataReceived(ServerCaps());
        CollectionAssert.AreEqual(sent[2], sent[6]);
        gate.OnDataReceived(oldConfirm);
        Assert.AreEqual(7, sent.Count);
        gate.OnDataReceived(newConfirm);
        gate.OnDataReceived(newConfirm);
        gate.OnDataReceived(resumed);
        Assert.AreEqual(8, sent.Count);
        CollectionAssert.AreEqual(Convert.FromHexString("7244414400000000"), sent[7]);
    }

    [TestMethod]
    public void NoDeviceIoOrResponsesToTruncationDuplicatesAndStaleIds()
    {
        var sent = new List<byte[]>();
        var mux = new StaticChannelMux((_, chunk) => sent.Add(chunk));
        var gate = new RdpdrAudioGateChannel(mux);
        mux.Register(gate);
        byte[] announce = Convert.FromHexString("72446E4901000C0001000000");
        byte[] confirm = Convert.FromHexString("7244434301000C0001000000");
        gate.OnDataReceived(announce);
        mux.BindServerChannelIds([1004]);
        for (int i = 0; i < announce.Length; ++i)
            gate.OnDataReceived(announce.AsSpan(0, i));
        gate.OnDataReceived(Convert.FromHexString("00006E4901000C0001000000"));
        gate.OnDataReceived(Convert.FromHexString("72446E4902000C0001000000"));
        gate.OnDataReceived(ServerCaps());
        gate.OnDataReceived(confirm);
        Assert.IsEmpty(sent);
        gate.OnDataReceived(announce);
        gate.OnDataReceived(announce);
        gate.OnDataReceived(confirm);
        gate.OnDataReceived(Convert.FromHexString("72445249FFFFFFFFFFFFFFFF"));
        var caps = ServerCaps();
        for (int i = 0; i < caps.Length; ++i)
            gate.OnDataReceived(caps.AsSpan(0, i));
        caps[10] = 0;
        gate.OnDataReceived(caps);
        Assert.AreEqual(2, sent.Count);
        gate.OnDataReceived(ServerCaps());
        gate.OnDataReceived(ServerCaps());
        gate.OnDataReceived(Convert.FromHexString("7244434301000C0002000000"));
        Assert.AreEqual(3, sent.Count);
        gate.OnDisconnected();
        gate.OnDataReceived(confirm);
        gate.OnConnected(1005);
        gate.OnDataReceived(confirm);
        Assert.AreEqual(3, sent.Count);
        gate.OnDataReceived(announce);
        Assert.AreEqual(5, sent.Count);
    }
}

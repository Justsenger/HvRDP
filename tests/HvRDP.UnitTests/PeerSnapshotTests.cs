using System.Runtime.InteropServices;
using HvRDP.Transport;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace HvRDP.UnitTests;

[TestClass]
public sealed class PeerSnapshotTests
{
    private const int Port = 52917;
    private const uint Vmms = 234;
    private static byte[] Table(bool client, uint? server)
    {
        var data = new List<uint> { (client ? 1u : 0u) + (server.HasValue ? 1u : 0u) };
        const uint loop = 0x0100007F;
        uint local = VmmsPeerVerifier.PortToNetworkOrder(Port);
        uint remote = VmmsPeerVerifier.PortToNetworkOrder(HvRdpLimits.VmConnectPort);
        if (client)
            data.AddRange([5, loop, local, loop, remote, (uint)Environment.ProcessId]);
        if (server.HasValue)
            data.AddRange([5, loop, remote, loop, local, server.Value]);
        return MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(data)).ToArray();
    }

    [TestMethod]
    public void MissingReverseRowCanSettleInNextSnapshot()
    {
        int count = 0;
        VmmsPeerVerifier.VerifySnapshots(Port, Vmms, () => Table(true, ++count == 1 ? null : Vmms));
        Assert.AreEqual(2, count);
    }

    [TestMethod]
    public void NeverPairsRowsFromSeparateSnapshots()
    {
        int count = 0;
        Assert.ThrowsExactly<HvRdpProtocolException>(() => VmmsPeerVerifier.VerifySnapshots(
            Port, Vmms, () => ++count == 1 ? Table(true, null) : Table(false, Vmms)));
        Assert.AreEqual(2, count);
    }

    [TestMethod]
    public void ConflictingOwnerFailsImmediately()
    {
        int count = 0;
        Assert.ThrowsExactly<HvRdpProtocolException>(() => VmmsPeerVerifier.VerifySnapshots(
            Port, Vmms, () => Table(true, ++count == 1 ? Vmms + 1 : Vmms)));
        Assert.AreEqual(1, count);
    }

    [TestMethod]
    public void MissingOwnerCannotWaitIndefinitely()
    {
        int count = 0;
        Assert.ThrowsExactly<HvRdpProtocolException>(() => VmmsPeerVerifier.VerifySnapshots(
            Port, Vmms, () => { count++; return Table(true, null); }));
        Assert.AreEqual(4, count);
    }
}

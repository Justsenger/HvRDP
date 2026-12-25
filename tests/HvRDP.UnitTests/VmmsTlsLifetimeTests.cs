using System.Security.Authentication;
using HvRDP.Transport;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace HvRDP.UnitTests;

[TestClass]
public sealed class VmmsTlsLifetimeTests
{
    [TestMethod]
    public async Task ReconnectUsesFullOuterHandshakeWithPerConnectionPeerVerification()
    {
        await using var first = new VmConnectTransport();
        await using var next = new VmConnectTransport();
        foreach (var transport in new[] { first, next })
        {
            var options = transport.CreateVmmsTlsOptions();
            Assert.IsFalse(options.AllowTlsResume);
            Assert.AreEqual(HvRdpLimits.LoopbackHost, options.TargetHost);
            Assert.AreEqual(SslProtocols.Tls12 | SslProtocols.Tls13, options.EnabledSslProtocols);
            Assert.IsNotNull(options.RemoteCertificateValidationCallback);
            Assert.AreSame(transport, options.RemoteCertificateValidationCallback.Target);
        }
    }
}

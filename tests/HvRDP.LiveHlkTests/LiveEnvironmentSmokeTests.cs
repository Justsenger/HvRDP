using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace HvRDP.LiveHlkTests;

[TestClass]
public sealed class LiveEnvironmentSmokeTests
{
    [TestMethod]
    public void SessionStopBeforeConnect_CompletesCleanlyWithoutVm()
    {
        var options = new HvRdpSessionOptions
        {
            VmId = Guid.Parse("12345678-1234-1234-1234-123456789abc"),
            EnhancedMode = false,
            Width = 1024,
            Height = 768,
        };
        var session = new HvRdpSession(options);
        session.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }
}

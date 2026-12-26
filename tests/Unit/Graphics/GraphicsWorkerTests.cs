using HvRDP.Graphics;

namespace HvRDP.Tests;

[TestClass]
public sealed class GraphicsWorkerTests
{
    [TestMethod]
    public async Task ReceiveThreadKeepsMtaThroughSuccessiveCallbacks()
    {
        await using var worker = new GraphicsReceiveThread();
        await worker;
        Assert.IsTrue(D3D11AndRdpgfxPipelineTests.IsMta());
        await Task.Yield();
        await worker;
        Assert.IsTrue(D3D11AndRdpgfxPipelineTests.IsMta());
        await Task.Yield();
    }
}

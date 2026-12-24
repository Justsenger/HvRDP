using System.Runtime.InteropServices;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace HvRDP.UnitTests;

[TestClass]
public sealed partial class GraphicsDisposalTests
{
    [LibraryImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int IsGUIThread(int convert);

    [TestMethod, DoNotParallelize]
    [DataRow(true)]
    [DataRow(false)]
    public async Task DisposingSessionLeavesNonGuiCallerUnchanged(bool software)
    {
        await using var session = new HvRdpSession(new()
        {
            VmId = Guid.NewGuid(), EnhancedMode = true, Width = 320, Height = 240,
            ForceSoftwareRendering = software
        });
        var pipeline = session.EnsureGfxPipeline()!;
        var state = await Task.Factory.StartNew(() =>
        {
            int before = IsGUIThread(0);
            session.DisposeAsync().AsTask().GetAwaiter().GetResult();
            return (before, after: IsGUIThread(0));
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)
            .WaitAsync(TimeSpan.FromSeconds(20));
        Assert.AreEqual(0, state.before);
        Assert.AreEqual(state.before, state.after, $"hardware = {pipeline.IsHardwareD3D11}");
    }
}

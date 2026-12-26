using System.Reflection;
using HvRDP.Codecs;
using HvRDP.Graphics;

namespace HvRDP.Tests;

[TestClass]
public sealed class ReplayBindingTests
{
    private delegate bool Decode(ushort surface, uint frame, ReadOnlySpan<byte> packet, Span<byte> output,
        int stride, bool alpha, int width, int height, int x, int y, Region16 region);

    private delegate void Fill(ushort surface, byte b, byte g, byte r, ReadOnlySpan<HvRdpRect> rectangles);

    [TestMethod]
    public async Task OfflineReplayCanBindDecoderAndGraphicsEntryPointsByName()
    {
        var assembly = typeof(HvRdpSession).Assembly;
        var decoder = assembly.GetType("HvRDP.Codecs.ProgressiveDecoder", throwOnError: true)!;
        Assert.AreEqual(typeof(Region16), assembly.GetType("HvRDP.Codecs.Region16", throwOnError: true));
        var decode = decoder.GetMethod("TryDecompress", BindingFlags.Instance | BindingFlags.Public)!
            .CreateDelegate<Decode>(Activator.CreateInstance(decoder));
        Assert.IsFalse(decode(0, 0, [], [], 0, false, 0, 0, 0, 0, new Region16()));

        await using var session = new HvRdpSession(new()
        {
            VmId = Guid.NewGuid(), EnhancedMode = true, ForceSoftwareRendering = true
        });
        var create = typeof(HvRdpSession).GetMethod("EnsureGfxPipeline", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var pipeline = (GfxSurfacePipeline)create.Invoke(session, null)!;
        Assert.AreSame(session.Runtime.Graphics.Current, pipeline);
        Assert.IsTrue(pipeline.ResetGraphics(320, 240, 1));
        Assert.IsTrue(pipeline.CreateSurface(7, 320, 240, GfxSurfacePixelFormat.Xrgb8888));
        var fill = pipeline.GetType().GetMethod("SolidFill")!.CreateDelegate<Fill>(pipeline);
        fill(7, 1, 2, 3, [new HvRdpRect(0, 0, 320, 240)]);
        pipeline.DeleteSurface(7);
    }
}

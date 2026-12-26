using HvRDP.Graphics;
using HvRDP.Memory;

namespace HvRDP.Tests.DisplayAndInput;

[TestClass]
public sealed class ResizeGateTests
{
    private sealed class Screen : IDisposable
    {
        internal readonly FrameCompositor Frames = new();
        internal readonly GfxSurfacePipeline Pipeline;
        private uint _sequence;

        internal Screen()
        {
            Pipeline = new(Frames, static () => { }, static _ => { }, forceSoftwareRendering: true);
            Assert.IsFalse(Pipeline.IsHardwareD3D11);
            Map(64, 0, 1);
            Paint(2, 80, new(0, 0, 64, 64));
            using var initial = Frames.ProduceNextFrame();
            Assert.IsNotNull(initial);
            Assert.AreEqual((byte)80, initial.Pixels[0]);
            Map(96, 100, 1000);
            Paint(1000, 0, new(0, 0, 96, 96));
            Assert.IsTrue(Pipeline.IsResizeDeferredPending);
            Assert.AreEqual(1000UL, Pipeline.ResizeGateStartMs);
            Assert.IsNull(Frames.ProduceNextFrame());
        }

        internal void Map(int edge, ulong reset, ulong mapped)
        {
            Assert.IsTrue(Pipeline.ResetGraphics(edge, edge, reset));
            Assert.IsTrue(Pipeline.CreateSurface(1, edge, edge, GfxSurfacePixelFormat.Xrgb8888));
            Pipeline.MapSurfaceToOutput(1, 0, 0, mapped);
        }

        internal void Paint(ulong now, byte blue, HvRdpRect rect)
        {
            Pipeline.StartFrame(0, ++_sequence);
            Pipeline.SolidFill(1, blue, 0, 0, [rect]);
            Pipeline.EndFrame(_sequence, now);
        }

        public void Dispose()
        {
            Pipeline.Dispose();
            Frames.Dispose();
        }
    }

    [TestMethod]
    [DataRow(-1, 800)]
    [DataRow(0, 800)]
    [DataRow(599, 201)]
    [DataRow(799, 1)]
    [DataRow(800, -1)]
    [DataRow(801, -1)]
    public void BlackFrameKeepsPreviousPixelsUntilDeadline(int delta, int wait)
    {
        using var screen = new Screen();
        var gfx = screen.Pipeline;
        var frames = screen.Frames;
        Assert.AreEqual(wait, gfx.GetResizeGateWaitTimeoutMs((ulong)(1000 + delta)));
        if (wait > 0)
        {
            Assert.IsTrue(gfx.IsResizeGateActive);
            Assert.IsNull(frames.ProduceNextFrame());
            using var previous = frames.CaptureLatestFrame();
            Assert.IsNotNull(previous);
            Assert.AreEqual(64, previous.Width);
            Assert.AreEqual((byte)80, previous.Pixels[0]);
        }
        Assert.AreEqual(Timeout.Infinite, gfx.GetResizeGateWaitTimeoutMs(1801));
        Assert.IsFalse(gfx.IsResizeGateActive);
        using var latest = frames.ProduceNextFrame();
        Assert.IsNotNull(latest);
        Assert.AreEqual((96, 96), (latest.Width, latest.Height));
        Assert.AreEqual((byte)0, latest.Pixels[0]);
        Assert.IsNull(frames.ProduceNextFrame());
    }

    [TestMethod]
    [DataRow(16, 16, 255, false)]
    [DataRow(64, 16, 255, true)]
    [DataRow(16, 64, 255, true)]
    [DataRow(80, 80, 255, true)]
    [DataRow(48, 48, 255, false)]
    [DataRow(95, 95, 255, false)]
    [DataRow(64, 16, 1, false)]
    public void FirstNonBlackPixelOnFullyPaintedSurfacePublishesImmediately(int x, int y, int blue, bool immediate)
    {
        using var screen = new Screen();
        screen.Paint(1799, (byte)blue, new(x, y, x + 1, y + 1));
        using var frame = screen.Frames.ProduceNextFrame();
        if (immediate)
        {
            Assert.IsNotNull(frame, $"Sampled non-L-shape pixel at ({x},{y}), blue={blue}, was held at 799 ms.");
            Assert.AreEqual((byte)blue, frame.Pixels[y * frame.Stride + x * 4]);
            Assert.IsFalse(screen.Pipeline.IsResizeGateActive);
            Assert.AreEqual(Timeout.Infinite, screen.Pipeline.GetResizeGateWaitTimeoutMs(1800));
            Assert.IsNull(screen.Frames.ProduceNextFrame());
        }
        else
        {
            // L-shape top-left-only, unsampled, or <=4 YUV black-noise frames remain gated until the 800 ms deadline.
            Assert.IsNull(frame);
            Assert.IsTrue(screen.Pipeline.IsResizeGateActive);
            Assert.AreEqual(Timeout.Infinite, screen.Pipeline.GetResizeGateWaitTimeoutMs(1800));
            using var flushed = screen.Frames.ProduceNextFrame();
            Assert.IsNotNull(flushed);
            Assert.AreEqual((byte)blue, flushed.Pixels[y * flushed.Stride + x * 4]);
        }
    }

    [TestMethod]
    public void SecondResizeReplacesDeferredBlackFrameAndRestartsDeadline()
    {
        using var screen = new Screen();
        screen.Map(120, 1600, 1700);
        screen.Paint(1701, 0, new(0, 0, 120, 120));
        Assert.AreEqual(700, screen.Pipeline.GetResizeGateWaitTimeoutMs(1800));
        Assert.IsNull(screen.Frames.ProduceNextFrame());
        screen.Pipeline.MapSurfaceToOutput(1, 0, 0, 2100);
        Assert.AreEqual(1, screen.Pipeline.GetResizeGateWaitTimeoutMs(2499));
        screen.Paint(2499, 200, new(0, 0, 120, 120));
        using var frame = screen.Frames.ProduceNextFrame();
        Assert.IsNotNull(frame);
        Assert.AreEqual(120, frame.Width);
        Assert.AreEqual((byte)200, frame.Pixels[0]);
        Assert.AreEqual(Timeout.Infinite, screen.Pipeline.GetResizeGateWaitTimeoutMs(2500));
        Assert.IsNull(screen.Frames.ProduceNextFrame());
    }
}

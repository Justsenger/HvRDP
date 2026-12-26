using HvRDP.Channels;
using static HvRDP.Graphics.RdpgfxCapVersions;

namespace HvRDP.Tests.DisplayAndInput;

[TestClass]
public sealed class BudgetTests
{
    [TestMethod]
    [DataRow(V81, false, 3840, 2160, 3840, 2160)]
    [DataRow(V81, true, 5120, 1440, 4096, 1152)]
    [DataRow(V81, false, 7680, 4320, 4096, 2304)]
    [DataRow(V100, false, 4096, 2304, 4096, 2304)]
    [DataRow(V100, false, 4094, 2303, 4094, 2303)]
    [DataRow(V100, false, 4096, 2305, 4080, 2288)]
    [DataRow(V100, false, 4098, 2160, 4096, 2144)]
    [DataRow(V100, true, 2306, 4096, 2288, 4080)]
    [DataRow(V100, false, 3072, 3072, 3072, 3072)]
    [DataRow(V100, false, 3072, 3073, 3056, 3056)]
    [DataRow(V100, false, 8192, 200, 4096, 200)]
    [DataRow(V111, true, 5120, 2880, 4096, 2304)]
    [DataRow(V112, false, 5120, 2880, 4096, 2304)]
    [DataRow(V112, true, 5120, 2880, 5120, 2880)]
    [DataRow(V112, true, 7680, 4320, 5456, 3056)]
    [DataRow(V112, true, 8192, 2047, 8176, 2032)]
    [DataRow(V112, true, 8192, 2032, 8192, 2032)]
    [DataRow(V113, false, 8192, 8192, 3072, 3072)]
    [DataRow(V113, true, 8192, 8192, 4080, 4080)]
    [DataRow(V115, true, 7680, 2160, 7680, 2160)]
    public void MacroblockBudgetAndFitAreStable(uint version, bool hevc, int w, int h, int x, int y)
    {
        var fit = DispChannel.FitDesktop(version, w, h, hevc);
        Assert.AreEqual((x, y), fit);
        Assert.AreEqual(fit, DispChannel.FitDesktop(version, x, y, hevc));
        long padded = 256L * ((x + 15) / 16) * ((y + 15) / 16);
        Assert.IsTrue(padded * 4 <= HvRdpLimits.MaxFrameBufferBytes);
        if (!hevc || version < V112)
            Assert.IsTrue(x <= 4096 && y <= 4096 && padded <= 0x900000);

        var p = new DisplayProbe { Version = version, Hevc = hevc };
        p.Display.RequestResize(w, h, 225, 0);
        Assert.AreEqual(new Layout(x, y, 225), p.Sent.Single());
        Assert.AreEqual((w, h, 225u), p.Display.GetDesktopState().Target);
        p.Display.OnGraphicsReset(x, y);
        p.Display.OnInteractiveDesktopReady();
        Assert.AreEqual(Timeout.Infinite, p.Display.GetWaitTimeoutMs(5000));
        Assert.HasCount(1, p.Sent);
    }

    [TestMethod]
    public void OddPortraitWidthRoundsDownBeforeTheChannelChecksPaddedArea()
    {
        Assert.AreEqual((2288, 4080), DispChannel.FitDesktop(V100, 2305, 4096, true));
        var p = new DisplayProbe { Version = V100, Hevc = true };
        p.Display.RequestResize(2305, 4096, 225, 0);
        Assert.AreEqual((2304, 4096, 225u), p.Display.GetDesktopState().Target);
        Assert.AreEqual(new Layout(2304, 4096, 225), p.Sent.Single());
    }

    [TestMethod]
    [DataRow(2560, 1440, 2560, 1440)]
    [DataRow(1440, 2560, 1440, 2560)]
    [DataRow(2560, 1441, 2544, 1424)]
    [DataRow(2562, 1400, 2560, 1392)]
    [DataRow(1920, 1920, 1920, 1920)]
    [DataRow(1920, 1921, 1904, 1904)]
    [DataRow(3840, 2160, 2560, 1440)]
    [DataRow(5120, 1440, 2560, 720)]
    [DataRow(7680, 4320, 2560, 1440)]
    [DataRow(8192, 200, 2560, 200)]
    public void FallbackOverridesCodecAndChecksFittedArea(int w, int h, int x, int y)
    {
        Assert.AreEqual((w, h) != (x, y), DispChannel.ExceedsFallbackBudget(w, h));
        Assert.IsFalse(DispChannel.ExceedsFallbackBudget(x, y));
        var p = new DisplayProbe(false) { Limited = true, Version = V115, Hevc = true };
        p.Display.PrepareReconnect(w, h, 325);
        p.Open(caps: DisplayProbe.Caps(1, (uint)x, (uint)y));
        Assert.AreEqual(new Layout(x, y, 325), p.Sent.Single());
        p.Display.OnClose();
        p.Display.QueueResize(w, h, 350);
        p.Open(2, DisplayProbe.Caps(1, 1, (uint)(x * y - 1)));
        p.Display.DrainPendingEventsOutsideLocks();
        Assert.AreEqual(0x57u, p.Errors.Last());
        Assert.HasCount(1, p.Sent);
    }

    [TestMethod]
    [DataRow(5120, 2880, 4096, 2304, 2560, 1440)]
    [DataRow(5120, 1440, 4096, 1152, 2560, 720)]
    [DataRow(7680, 2160, 4096, 1152, 2560, 720)]
    public void LiveModeChangesRecomputeSameIntentBeforeDispatch(int w, int h, int avcW, int avcH, int smallW, int smallH)
    {
        var p = new DisplayProbe { Version = V81 };
        var d = p.Display;
        d.RequestResize(w, h, 125, 1000);
        d.OnGraphicsReset(avcW, avcH);
        p.Version = V100;
        p.Hevc = true;
        d.QueueResize(w, h, 150);
        Assert.AreEqual(1, d.GetWaitTimeoutMs(1199));
        p.Version = V112;
        d.GetWaitTimeoutMs(1200);
        d.OnGraphicsReset(w, h);
        p.Hevc = false;
        d.RequestResize(w, h, 150, 1400);
        d.OnGraphicsReset(avcW, avcH);
        p.Hevc = p.Limited = true;
        d.RequestResize(w, h, 150, 1600);
        d.OnGraphicsReset(smallW, smallH);
        p.Version = V115;
        d.OnInteractiveDesktopReady();
        d.GetWaitTimeoutMs(5000);
        CollectionAssert.AreEqual(new Layout[]
        {
            new(avcW, avcH, 125), new(w, h, 150), new(avcW, avcH, 150), new(smallW, smallH, 150)
        }, p.Sent);
    }

    [TestMethod]
    [DataRow(3840, 2160, 150u, true)]
    [DataRow(5121, 2880, 500u, true)]
    [DataRow(8192, 2047, 100u, true)]
    [DataRow(8192, 2048, 100u, false)]
    [DataRow(7680, 4320, 100u, false)]
    [DataRow(8193, 200, 100u, false)]
    [DataRow(200, 8193, 100u, false)]
    [DataRow(199, 200, 100u, false)]
    [DataRow(200, 199, 100u, false)]
    [DataRow(200, 200, 99u, false)]
    [DataRow(200, 200, 501u, false)]
    public Task PublicResizeValidatesBeforeReplacingIntent(int w, int h, uint scale, bool accepted)
        => Offline.CheckInput(runtime =>
        {
            Assert.IsTrue(runtime.Input.RequestResize(1280, 720, 125));
            Assert.AreEqual(accepted, runtime.Input.RequestResize(w, h, scale));
            var expected = accepted ? (w & ~1, h, scale) : (1280, 720, 125u);
            Assert.AreEqual(expected, Offline.Display(runtime).GetDesktopState().Target);
            Assert.AreEqual(0, runtime.Run.Outbound.Count);
        }, ready: false);

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task VersionSwitchDoesNotConsumePendingInputOrScale(bool confirm)
        => Offline.CheckInput(runtime =>
        {
            Assert.IsTrue(runtime.Input.RequestResize(5120, 1440, 225));
            foreach (uint version in (ReadOnlySpan<uint>)[V81, V100, V112, V115, V81])
            {
                runtime.OnGfxCapsUpdatedInternal(version, confirm);
                Assert.AreEqual(version == V81, runtime.RequiresLocalDesktopScale);
                Assert.AreEqual(version, runtime.NegotiatedGfxVersion);
                Assert.AreEqual((5120, 1440, 225u), Offline.Display(runtime).GetDesktopState().Target);
                Assert.AreEqual((version, confirm), runtime.Run.CapsEvents.Dequeue());
            }
        });
}

using HvRDP.Codecs;

namespace HvRDP.Tests;

[TestClass]
public sealed class GeometryBoundaryTests
{
    [TestMethod]
    public void CheckedRect_RandomInputsNeverOverflow()
    {
        var rng = new Random(0x5A17_2026);
        Span<byte> scratch = stackalloc byte[256];
        for (int i = 0; i < 100_000; i++)
        {
            int x = rng.Next(int.MinValue, int.MaxValue);
            int y = rng.Next(int.MinValue, int.MaxValue);
            int w = rng.Next(int.MinValue, int.MaxValue);
            int h = rng.Next(int.MinValue, int.MaxValue);
            int sw = rng.Next(-10, 16384);
            int sh = rng.Next(-10, 16384);

            if (CheckedRect.TryValidate(x, y, w, h, sw, sh, out var r))
            {
                Assert.IsTrue(r.IsWithin(sw, sh));
            }
            if (CheckedRect.TryGetRowSpan(scratch, 64, x & 31, y & 7, (w & 15) + 1, out var span))
            {
                Assert.IsTrue(span.Length <= scratch.Length);
            }
        }
    }
}

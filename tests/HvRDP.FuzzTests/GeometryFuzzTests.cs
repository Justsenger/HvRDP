using HvRDP.Codecs;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace HvRDP.FuzzTests;

[TestClass]
public sealed class GeometryFuzzTests
{
    [TestMethod]
    public void CheckedRect_Fuzz100kRandomInputsNeverOverflows()
    {
        var rng = new Random(0x5A17_2026);
        Span<byte> dummy = stackalloc byte[256];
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
            if (CheckedRect.TryGetRowSpan(dummy, 64, x & 31, y & 7, (w & 15) + 1, out var span))
            {
                Assert.IsTrue(span.Length <= dummy.Length);
            }
        }
    }
}

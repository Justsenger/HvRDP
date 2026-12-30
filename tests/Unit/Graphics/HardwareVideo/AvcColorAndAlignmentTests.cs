using HvRDP.Graphics;
using static HvRDP.Graphics.D3D11ComInterop;

namespace HvRDP.Tests;

[TestClass, DoNotParallelize]
public sealed unsafe class AvcColorAndAlignmentTests
{
    private static readonly HvRdpRect Full = new(0, 0, 64, 64);

    [TestMethod]
    public void PartitionWidthUsesTheVersionAndIsBoundedByTheTexture()
    {
        for (uint width = 1; width <= 8192; width++)
        {
            uint a16 = 16 * ((width + 15) / 16), a32 = 32 * ((width + 31) / 32);
            Assert.AreEqual(a16, D3D11Backend.AuxiliaryWidth(width, 8192));
            Assert.AreEqual(a16, D3D11Backend.AuxiliaryWidth(width, 8192, false));
            Assert.AreEqual(a32, D3D11Backend.AuxiliaryWidth(width, 8192, true));
        }
        Assert.AreEqual(1696u, D3D11Backend.AuxiliaryWidth(1680, 1792, true));
        Assert.AreEqual(3456u, D3D11Backend.AuxiliaryWidth(3440, 3584, true));
        Assert.AreEqual(1680u, D3D11Backend.AuxiliaryWidth(1679, 1680, true));
        Assert.AreEqual(1664u, D3D11Backend.AuxiliaryWidth(1679, 1664, false));
    }

    [TestMethod]
    public void NeitherVersionSplitsDecoderHistoryOnAnAuxiliaryHeader()
    {
        foreach (bool v2 in new[] { false, true })
        foreach (bool hasMain in new[] { false, true })
        foreach (byte kind in new byte[] { 1, 5, 6, 7, 8, 9, 14 })
        {
            bool? shared = false;
            Assert.IsTrue(D3D11Backend.SharedAuxiliary(ref shared, v2, hasMain, [0, 0, 1, kind, 80]));
            Assert.IsTrue(shared);
        }
    }

    private sealed class Observer : IHvRdpDiagnosticSink
    {
        internal readonly List<HvRdpDiagnosticEvent> Errors = [];

        public void OnDiagnostic(in HvRdpDiagnosticEvent diagnostic)
        {
            if (diagnostic.Kind == HvRdpDiagnosticKind.VideoDecoderFailed) Errors.Add(diagnostic);
        }
    }

    [TestMethod, TestCategory("HardwareGpu")]
    public void FailedRenderTargetCreationReportsAndThrowsBeforeSubmittingInput()
    {
        var observer = new Observer();
        var device = new D3D11Backend(new object(), false, false, false, observer);
        try
        {
            Assert.IsTrue(device.IsHardwareD3D11);
            using var s = new GfxSurface { Width = 0, Height = 64 };
            var ex = Assert.ThrowsExactly<HvRdpProtocolException>(
                () => device.DecodeAvc444(s, true, 3, [Full], [1], [Full], [2]));
            Assert.AreEqual(HvRdpErrorCode.CodecError, ex.ErrorCode);
            Assert.IsInstanceOfType<DxgiVideoMftDecoder.VideoDecodeFailure>(ex.InnerException);
            Assert.AreEqual(VideoCodecMask.H264, ((DxgiVideoMftDecoder.VideoDecodeFailure)ex.InnerException).Codec);
            var e = observer.Errors.Single();
            Assert.AreEqual((long)RdpgfxCodecIds.Avc444V2, e.State);
            Assert.AreEqual(64L, e.Value);
            Assert.IsNull(s.MainDecoder);
            Assert.IsFalse(s.HasContent);
        }
        finally { device.ReleaseD3D11Objects(); }
    }

    private static void WithSurface(int width, int height, Action<D3D11Backend, GfxSurface> check)
    {
        var d = new D3D11Backend(new object(), false, false, false);
        try
        {
            Assert.IsTrue(d.CanDecodeH264);
            using var s = new GfxSurface { Width = width, Height = height };
            Assert.IsTrue(d.CreateTexture(s));
            Assert.IsTrue(d.EnsureCpuMirrorLocked(s, new(0, 0, width, height), false));
            check(d, s);
        }
        finally { d.ReleaseD3D11Objects(); }
        Assert.AreEqual(0u, d.DeviceRefsAfterRelease);
    }

    // 64×64 基线 IDR，逐宏块写 I_PCM。测试分量均非零，样本内无需插入防竞争字节。
    private static byte[] Picture(Func<int, int, int> y, Func<int, int, int> u, Func<int, int, int> v)
    {
        List<byte> data =
        [
            0,0,0,1,0x67,0x42,0xc0,0x0a,0xda,0x10,0x99,
            0,0,0,1,0x68,0xce,0x3c,0x80,
            0,0,0,1,0x65,0xb8,0x4a,0x0d,0
        ];
        for (int by = 0; by < 4; by++)
        for (int bx = 0; bx < 4; bx++)
        {
            if (bx + by != 0) data.AddRange([0x0d, 0]);
            Add(y, 16);
            Add(u, 8);
            Add(v, 8);
            void Add(Func<int, int, int> sample, int n)
            {
                for (int row = 0; row < n; row++)
                for (int col = 0; col < n; col++)
                    data.Add(checked((byte)sample(bx * n + col, by * n + row)));
            }
        }
        data.Add(0x80);
        return data.ToArray();
    }

    private static int Gray(int x, int y) => 128;
    private static int Luma(int x, int y) => 1 + (17 * x + 23 * y) % 255;

    private static void Pixel(GfxSurface s, int x, int y, int luma, int u, int v)
    {
        // 按独立的字节偏置公式计算，包含负数算术右移、饱和和半格向上舍入。
        static int Clip(int n) => Math.Clamp(n >> 8, 0, 255);
        int r = Clip(256 * luma + 403 * v - 0xc900);
        int g = Clip(256 * luma - 48 * u - 120 * v + 0x5480);
        int b = Clip(256 * luma + 475 * u - 0xed00);
        var p = s.CpuMirror!.AsSpan(y * s.CpuStride + x * 4, 4);
        if (p[0] != b || p[1] != g || p[2] != r || p[3] != 255)
            Assert.Fail($"({x},{y}) YUV=({luma},{u},{v}) 预期 BGRA={b:X2}{g:X2}{r:X2}FF，实际 {Convert.ToHexString(p)}");
    }

    [TestMethod, TestCategory("HardwareGpu")]
    public void Avc420RoundsAllChannelsBeforeTheSignedShift() => WithSurface(64, 64, (d, s) =>
    {
        static int U(int x, int y) => 1 + (x * 31 + y) % 255;
        static int V(int x, int y) => 1 + (x + y * 37) % 255;
        d.DecodeAvc420(s, [Full], Picture(Luma, U, V));
        Assert.IsTrue(d.ReadbackRectToCpuLocked(s, Full));
        for (int y = 0; y < 64; y++)
        for (int x = 0; x < 64; x++)
            Pixel(s, x, y, Luma(x, y), U(x / 2, y / 2), V(x / 2, y / 2));
    });

    private static int Delta(int x, int y, bool v)
    {
        ReadOnlySpan<int> values = [-31, -30, -29, 0, 29, 30, 31, 120, -120];
        return values[(x / 2 + 7 * (y / 2) + (v ? 3 : 0)) % values.Length];
    }

    // 从空间图案正向打包，左上 m=128，三邻和为 384−Delta。各分量独立跨越阈值。
    private static int Chroma(int x, int y, bool v)
    {
        int offset = (x / 2 + 3 * (y / 2) + (v ? 9 : 0)) % 41 - 20;
        if ((y & 1) != 0) return (x & 1) == 0 ? 128 + offset : 128 - offset;
        return (x & 1) == 0 ? 128 : 128 - Delta(x, y, v);
    }

    private static byte[] Auxiliary(bool v2, int partition = 64)
    {
        if (!v2)
            return Picture((x, y) => Chroma(x, y / 16 * 16 + y % 8 * 2 + 1, y % 16 >= 8),
                (i, j) => Chroma(2 * i + 1, 2 * j, false), (i, j) => Chroma(2 * i + 1, 2 * j, true));
        int half = partition / 2, quarter = partition / 4;
        return Picture((x, y) => x < partition ? Chroma(x % half * 2 + 1, y, x >= half) : 17,
            (i, j) => i < half ? Chroma(i % quarter * 4, 2 * j + 1, i >= quarter) : 33,
            (i, j) => i < half ? Chroma(i % quarter * 4 + 2, 2 * j + 1, i >= quarter) : 49);
    }

    private static int Expected(int x, int y, bool v, int width, int height)
    {
        if (((x | y) & 1) != 0) return Chroma(x, y, v);
        int delta = Delta(x, y, v);
        return x + 1 < width && y + 1 < height && Math.Abs(delta) >= 31 ? 128 + delta : 128;
    }

    [TestMethod, TestCategory("HardwareGpu")]
    [DataRow(false, 0, 64, 64)]
    [DataRow(true, 0, 48, 64)]
    [DataRow(true, 0, 32, 64)]
    [DataRow(true, 3, 47, 49)]
    [DataRow(false, 0, 47, 49)]
    public void AdaptivePixelsKeepDelta30AndRestore31(bool v2, int lc, int width, int height) =>
        WithSurface(width, height, (d, s) =>
        {
            d.DecodeAvc444(s, v2, (byte)lc, [Full], Picture(Luma, Gray, Gray), [Full], Auxiliary(v2, width == 32 ? 32 : 64));
            Assert.IsNotNull(s.MainDecoder);
            Assert.IsNull(s.AuxDecoder);
            Assert.IsTrue(s.MainNv12.Texture != null && s.AuxNv12.Texture != null && s.MainNv12.Texture != s.AuxNv12.Texture);
            Assert.AreEqual(64u, s.AuxNv12.Width);
            Assert.IsTrue(d.ReadbackRectToCpuLocked(s, Full));
            for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
                Pixel(s, x, y, Luma(x, y), Expected(x, y, false, width, height), Expected(x, y, true, width, height));
        });

    [TestMethod, TestCategory("HardwareGpu")]
    public void Lc3V1ReadsBothVPlanesByColumnAndRowParity() => WithSurface(64, 64, (d, s) =>
    {
        static int U(int x, int y) => 61 + (x + 17 * y) % 111;
        static int V(int x, int y) => 79 + (x * 21 + 3 * y) % 113;
        static int X(int i) => i / 2 * 4 + i % 2;
        var main = Picture(Luma, (i, j) => V(X(i), 2 * j), (i, j) => V(X(i), 2 * j + 1));
        var aux = Picture(U, (i, j) => V(X(i) + 2, 2 * j), (i, j) => V(X(i) + 2, 2 * j + 1));
        d.DecodeAvc444(s, false, 3, [Full], main, [Full], aux);
        Assert.IsTrue(d.ReadbackRectToCpuLocked(s, Full));
        for (int y = 0; y < 64; y++)
        for (int x = 0; x < 64; x++)
            Pixel(s, x, y, Luma(x, y), U(x, y), V(x, y));
    });

    [TestMethod, TestCategory("HardwareGpu")]
    [DataRow(false, 0)]
    [DataRow(true, 0)]
    [DataRow(false, 1)]
    [DataRow(false, 3)]
    public void SingleAndDiagnosticTargetsMatchEveryBgraByte(bool v2, int lc) => WithSurface(64, 64, (d, s) =>
    {
        byte[] main = Picture(Luma, Gray, Gray), aux = Auxiliary(v2);
        d.DecodeAvc444(s, v2, (byte)lc, [Full], main, [Full], aux);
        Assert.IsTrue(s.HasContent && s.TexY444 == null && s.TexU444 == null && s.TexV444 == null);
        Assert.IsTrue(d.ReadbackRectToCpuLocked(s, Full));
        byte[] production = s.CpuMirror!.ToArray();
        d.Fill(s, 0xff00ffff, [Full]);
        d.EnableYuv444DiagnosticTargets = true;
        d.DecodeAvc444(s, v2, (byte)lc, [Full], main, [Full], aux);
        Assert.IsTrue(s.TexY444 != null && s.TexU444 != null && s.TexV444 != null);
        Assert.IsTrue(d.ReadbackRectToCpuLocked(s, Full));
        CollectionAssert.AreEqual(production, s.CpuMirror);
    });

    private static byte[] ReadPlane(D3D11Backend d, void* texture)
    {
        Texture2D_GetDesc(texture, out var desc);
        desc.Usage = D3D11_USAGE_STAGING;
        desc.BindFlags = 0;
        desc.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
        Assert.AreEqual(0, Device_CreateTexture2D(d.Device, in desc, out void* staging));
        try
        {
            Context_CopySubresourceRegion(d.Context, staging, 0, 0, 0, 0, texture, 0, null);
            Assert.AreEqual(0, Context_Map(d.Context, staging, 0, D3D11_MAP_READ, 0, out var map));
            try
            {
                int width = (int)desc.Width;
                var result = new byte[width * (int)desc.Height];
                for (int y = 0; y < desc.Height; y++)
                    new ReadOnlySpan<byte>((byte*)map.pData + y * map.RowPitch, width).CopyTo(result.AsSpan(y * width));
                return result;
            }
            finally { Context_Unmap(d.Context, staging, 0); }
        }
        finally { SafeRelease(ref staging); }
    }

    private static void CheckRegion(D3D11Backend d, GfxSurface s, HvRdpRect region)
    {
        Assert.IsTrue(d.ReadbackRectToCpuLocked(s, Full));
        var yy = ReadPlane(d, s.TexY444);
        var uu = ReadPlane(d, s.TexU444);
        var vv = ReadPlane(d, s.TexV444);
        for (int y = 0; y < 64; y++)
        for (int x = 0; x < 64; x++)
        {
            bool inside = region.Contains(new(x, y, x + 1, y + 1));
            int i = 64 * y + x;
            if (yy[i] != Luma(x, y) || uu[i] != (inside ? Chroma(x, y, false) : 128)
                || vv[i] != (inside ? Chroma(x, y, true) : 128))
                Assert.Fail($"持久平面写入范围错误，位置 ({x},{y})，矩形 {region}");
            Pixel(s, x, y, Luma(x, y), inside ? Expected(x, y, false, 64, 64) : 128,
                inside ? Expected(x, y, true, 64, 64) : 128);
        }
    }

    [TestMethod, TestCategory("HardwareGpu")]
    [DataRow(false)]
    [DataRow(true)]
    public void OddDamageNeverWritesExpandedNeighborsEvenOnTheNextFrame(bool v2) => WithSurface(64, 64, (d, s) =>
    {
        d.EnableYuv444DiagnosticTargets = true;
        byte[] main = Picture(Luma, Gray, Gray), aux = Auxiliary(v2);
        d.DecodeAvc444(s, v2, 1, [Full], main, [], []);
        var decoder = s.MainDecoder;
        for (int parity = 0; parity < 16; parity++)
        {
            var r = new HvRdpRect(2 + (parity & 1), 12 + ((parity >> 1) & 1),
                20 + ((parity >> 2) & 1), 18 + ((parity >> 3) & 1));
            d.DecodeAvc444(s, v2, 0, [Full], main, [r], aux);
            CheckRegion(d, s, r);
        }

        // 辅流仅更新一个偶偶中心。必须能读到三邻，却不能将它们写回持久平面。
        d.DecodeAvc444(s, v2, 1, [Full], main, [], []);
        HvRdpRect single = new(0, 0, 1, 1);
        d.DecodeAvc444(s, v2, 2, [single], aux, [], []);
        CheckRegion(d, s, single);
        d.DecodeAvc444(s, v2, 1, [single], main, [], []);
        CheckRegion(d, s, default);

        // 先让三邻保留极端历史色度，再只重画主图中心。不得从旧邻点做逆均值。
        static int Low(int x, int y) => 1;
        d.DecodeAvc444(s, v2, 2, [new(0, 0, 2, 2)], Picture(Low, Low, Low), [], []);
        Assert.IsTrue(d.ReadbackRectToCpuLocked(s, Full));
        Pixel(s, 0, 0, Luma(0, 0), 255, 255);
        Pixel(s, 1, 0, Luma(1, 0), 1, 1);
        d.DecodeAvc444(s, v2, 1, [single], main, [], []);
        Assert.IsTrue(d.ReadbackRectToCpuLocked(s, Full));
        Pixel(s, 0, 0, Luma(0, 0), 128, 128);
        Pixel(s, 1, 0, Luma(1, 0), 1, 1);
        Assert.AreSame(decoder, s.MainDecoder);
        Assert.IsNull(s.AuxDecoder);
    });

    [TestMethod, TestCategory("HardwareGpu")]
    [DataRow(false)]
    [DataRow(true)]
    public void AuxiliaryFirstKeepsHistoryButPublishesNothingUntilMainArrives(bool v2) => WithSurface(64, 64, (d, s) =>
    {
        d.EnableYuv444DiagnosticTargets = true;
        byte[] main = Picture(Luma, Gray, Gray), aux = Auxiliary(v2);
        d.DecodeAvc444(s, v2, 2, [Full], aux, [], []);
        var decoder = s.MainDecoder;
        Assert.IsNotNull(decoder);
        Assert.IsNull(s.AuxDecoder);
        Assert.IsTrue(s.MainNv12.Texture == null && s.AuxNv12.Texture != null);
        Assert.IsFalse(s.HasContent);
        Assert.AreEqual(0, s.FrameDirtyCount);
        d.DecodeAvc444(s, v2, 3, [Full], main, [Full], []);
        CheckRegion(d, s, default);
        d.DecodeAvc444(s, v2, 2, [Full], aux, [], []);
        CheckRegion(d, s, Full);
        Assert.AreSame(decoder, s.MainDecoder);

        // 只有 AUD，不会产出新主图。即使辅助流解码成功，也不能重用前一幅主图。
        s.FrameDirtyCount = 0;
        s.GpuAheadValid = false;
        d.DecodeAvc444(s, v2, 0, [Full], [0, 0, 1, 9, 16], [Full], main);
        Assert.AreEqual(0, s.FrameDirtyCount);
        Assert.IsFalse(s.GpuAheadValid);
        CheckRegion(d, s, Full);
    });

    [TestMethod, TestCategory("HardwareGpu")]
    [DataRow(false)]
    [DataRow(true)]
    public void DamageAndGpuAheadStopAtBothDecodedTextures(bool v2) => WithSurface(80, 80, (d, s) =>
    {
        HvRdpRect partial = new(59, 57, 78, 72), outside = new(64, 64, 80, 80);
        d.DecodeAvc444(s, v2, 0, [partial, outside], Picture(Luma, Gray, Gray), [partial, outside], Auxiliary(v2));
        Assert.AreEqual(64u, s.MainNv12.Width);
        Assert.AreEqual(64u, s.AuxNv12.Height);
        Assert.AreEqual(1, s.FrameDirtyCount);
        Assert.AreEqual(new HvRdpRect(59, 57, 64, 64), s.FrameDirty[0]);
        Assert.AreEqual(s.FrameDirty[0], s.GpuAheadBox);
        Assert.IsTrue(d.ReadbackRectToCpuLocked(s, new(0, 0, 80, 80)));
        Pixel(s, 63, 63, Luma(63, 63), Chroma(63, 63, false), Chroma(63, 63, true));
        Pixel(s, 64, 63, 0, 128, 128);
        Pixel(s, 63, 64, 0, 128, 128);
        s.FrameDirtyCount = 0;
        s.GpuAheadValid = false;
        d.DecodeAvc444(s, v2, 2, [outside], Auxiliary(v2), [], []);
        Assert.AreEqual(0, s.FrameDirtyCount);
        Assert.IsFalse(s.GpuAheadValid);
    });

    [TestMethod, TestCategory("HardwareGpu")]
    [DataRow(false)]
    [DataRow(true)]
    public void HeaderlessAuxiliaryUsesPrimaryParameterSetsAndNeverOverwritesMain(bool v2) =>
        WithSurface(64, 64, (d, s) =>
        {
            d.EnableYuv444DiagnosticTargets = true;
            // 移去辅助 IDR 前的 SPS、PPS。参数集只能来自同一次双流提交的主图。
            byte[] aux = Auxiliary(v2);
            ReadOnlySpan<byte> idr = aux.AsSpan(19);
            Assert.IsTrue(idr.StartsWith((ReadOnlySpan<byte>)[0, 0, 0, 1, 0x65]));
            d.DecodeAvc444(s, v2, 0, [Full], Picture(Luma, Gray, Gray), [Full], idr);
            CheckRegion(d, s, Full);
            Assert.IsNull(s.AuxDecoder);

            // 跨版本的单独辅流及复用同一纹理的 AVC420 均不能引用旧的 444 主图。
            s.FrameDirtyCount = 0;
            d.DecodeAvc444(s, !v2, 2, [Full], Auxiliary(!v2), [], []);
            Assert.AreEqual(0, s.FrameDirtyCount);
            d.DecodeAvc444(s, v2, 1, [Full], Picture(Luma, Gray, Gray), [], []);
            d.DecodeAvc420(s, [Full], Picture(Gray, Gray, Gray));
            s.FrameDirtyCount = 0;
            d.DecodeAvc444(s, v2, 2, [Full], aux, [], []);
            Assert.AreEqual(0, s.FrameDirtyCount);
            Assert.IsTrue(d.ReadbackRectToCpuLocked(s, Full));
            Pixel(s, 1, 0, 128, 128, 128);
        });

    [TestMethod, TestCategory("HardwareGpu")]
    [DataRow(false)]
    [DataRow(true)]
    public void IncompleteFirstAuxiliaryDoesNotPublishOrAllocateABlankMain(bool v2) =>
        WithSurface(64, 64, (d, s) =>
        {
            try
            {
                byte[] incomplete = v2 ? [0, 0, 1, 0x65] : [0, 0, 1, 0x41];
                d.DecodeAvc444(s, v2, 2, [Full], incomplete, [], []);
            }
            catch (HvRdpProtocolException ex)
            {
                Assert.AreEqual(HvRdpErrorCode.CodecError, ex.ErrorCode);
                Assert.IsInstanceOfType<DxgiVideoMftDecoder.VideoDecodeFailure>(ex.InnerException);
            }
            Assert.IsNotNull(s.MainDecoder);
            Assert.IsNull(s.AuxDecoder);
            Assert.IsTrue(s.MainNv12.Texture == null && s.AuxNv12.Texture == null);
            Assert.IsFalse(s.HasContent || s.GpuAheadValid);
            Assert.AreEqual(0, s.FrameDirtyCount);
        });
}

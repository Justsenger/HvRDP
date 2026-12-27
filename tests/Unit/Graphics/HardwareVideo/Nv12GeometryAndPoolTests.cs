using HvRDP.Graphics;
using HvRDP.Tests.GpuMemory;
using static HvRDP.Graphics.D3D11ComInterop;

namespace HvRDP.Tests.HardwareVideo;

[TestClass, DoNotParallelize]
public sealed unsafe class Nv12GeometryAndPoolTests : TrackResources
{
    private static D3D11_TEXTURE2D_DESC Nv12(uint width = 1920, uint height = 1088, uint layers = 1) => new()
    {
        Width = width,
        Height = height,
        MipLevels = 1,
        ArraySize = layers,
        Format = DXGI_FORMAT_NV12,
        SampleDesc = new() { Count = 1 }
    };

    private static MFVideoArea Area(short x, short y, int width, int height) => new()
    {
        OffsetX = new() { Value = x },
        OffsetY = new() { Value = y },
        Width = width,
        Height = height
    };

    [TestMethod]
    public void LastArrayLayerIsValidButNoOtherMipOrSampleLayoutIsAccepted()
    {
        var desc = Nv12(layers: 4);
        Assert.IsTrue(Nv12GpuTexture.TryPlanNv12Copy(desc, 3, null, out var plan));
        Assert.IsTrue(plan.WholeSource);
        Assert.AreEqual((1920u, 1088u), (plan.Width, plan.Height));
        Assert.IsFalse(Nv12GpuTexture.TryPlanNv12Copy(desc, 4, null, out _));
        Assert.IsFalse(Nv12GpuTexture.TryPlanNv12Copy(desc, uint.MaxValue, null, out _));
        Assert.IsFalse(Nv12GpuTexture.TryPlanNv12Copy(Nv12(layers: 0), 0, null, out _));
        Assert.IsFalse(Nv12GpuTexture.TryPlanNv12Copy(desc with { MipLevels = 0 }, 0, null, out _));
        Assert.IsFalse(Nv12GpuTexture.TryPlanNv12Copy(desc with { MipLevels = 2 }, 0, null, out _));
        Assert.IsFalse(Nv12GpuTexture.TryPlanNv12Copy(desc with { Format = 104 }, 0, null, out _)); // P010
        desc.SampleDesc.Count = 2;
        Assert.IsFalse(Nv12GpuTexture.TryPlanNv12Copy(desc, 0, null, out _));
        desc.SampleDesc = new() { Count = 1, Quality = 1 };
        Assert.IsFalse(Nv12GpuTexture.TryPlanNv12Copy(desc, 0, null, out _));
    }

    [TestMethod, TestCategory("HardwareGpu")]
    [DataRow(0u, 2u)]
    [DataRow(2u, 0u)]
    [DataRow(1919u, 1080u)]
    [DataRow(1920u, 1079u)]
    [DataRow(uint.MaxValue - 1, 2u)]
    public void InvalidStorageIsRejectedAndClearsPreviousViews(uint width, uint height)
    {
        Assert.IsFalse(Nv12GpuTexture.TryPlanNv12Copy(Nv12(width, height), 0, null, out _));
        using var rig = new TextureRig();
        Nv12GpuTexture texture = default;
        try
        {
            Assert.IsTrue(texture.Ensure(rig.Backend.Device, 64, 64));
            Assert.IsFalse(texture.Ensure(rig.Backend.Device, width, height));
            Assert.IsTrue(texture.Texture == null && texture.SrvY == null && texture.SrvUV == null);
            Assert.AreEqual(0u, texture.Height | texture.Width | texture.VisibleWidth | texture.VisibleHeight);
        }
        finally
        {
            texture.Dispose();
        }
    }

    [TestMethod]
    public void MinimumApertureDistinguishesMissingMalformedAndValidBlobs()
    {
        Assert.IsFalse(Nv12GpuTexture.TryReadMinimumDisplayAperture(null, out _, out _));
        Assert.IsTrue(EnsureLoaded() && IsMediaFoundationLoaded);
        Assert.AreEqual(S_OK, MFStartup());
        void* type = null;
        try
        {
            Assert.AreEqual(S_OK, MFCreateMediaType(out type));
            Assert.IsTrue(Nv12GpuTexture.TryReadMinimumDisplayAperture(type, out var aperture, out _));
            Assert.IsNull(aperture);

            Assert.AreEqual(S_OK, Attributes_SetBlob(type, MF_MT_MINIMUM_DISPLAY_APERTURE, [0, 1]));
            Assert.IsFalse(Nv12GpuTexture.TryReadMinimumDisplayAperture(type, out aperture, out _));
            Assert.IsNull(aperture);

            var area = Area(2, 4, 1917, 1079);
            Assert.AreEqual(S_OK, Attributes_SetBlob(type, MF_MT_MINIMUM_DISPLAY_APERTURE,
                new ReadOnlySpan<byte>(&area, sizeof(MFVideoArea))));
            Assert.IsTrue(Nv12GpuTexture.TryReadMinimumDisplayAperture(type, out aperture, out int hr));
            Assert.AreEqual(S_OK, hr);
            Assert.IsTrue(Nv12GpuTexture.TryPlanNv12Copy(Nv12(), 0, aperture, out var plan));
            Assert.IsFalse(plan.WholeSource);
            var box = plan.SourceBox;
            Assert.AreEqual((2u, 4u, 0u, 1920u, 1088u, 1u),
                (box.Left, box.Top, box.Front, box.Right, box.Bottom, box.Back));
            Assert.AreEqual((1918u, 1084u), (plan.Width, plan.Height));
            Assert.AreEqual((1917u, 1079u), (plan.VisibleWidth, plan.VisibleHeight));
        }
        finally
        {
            SafeRelease(ref type);
            _ = MFShutdown();
        }
    }

    [TestMethod]
    public void RejectsFractionalOddNegativeEmptyAndOverflowingApertures()
    {
        var valid = Area(2, 4, 1918, 1084);
        Assert.IsTrue(Nv12GpuTexture.TryPlanNv12Copy(Nv12(), 0, valid, out _));
        MFVideoArea[] invalid =
        [
            Area(1, 0, 10, 10), Area(0, 1, 10, 10), Area(-2, 0, 10, 10), Area(0, -2, 10, 10),
            Area(0, 0, 0, 1080), Area(0, 0, 1920, -1), Area(2, 4, 1919, 1084), Area(2, 4, 1918, 1085),
            Area(2, 4, int.MaxValue, 1), Area(2, 4, 1, int.MaxValue),
            valid with { OffsetX = new() { Fract = 1 } }, valid with { OffsetY = new() { Fract = 1 } }
        ];
        foreach (var area in invalid)
            Assert.IsFalse(Nv12GpuTexture.TryPlanNv12Copy(Nv12(), 0, area, out _));
    }

    [TestMethod, TestCategory("HardwareGpu")]
    [DataRow(0, 0)]
    [DataRow(2, 4)]
    public void Avc444V1CopiesLastArrayLayerIncludingRows1080Through1083(int left, int top)
    {
        using var rig = new TextureRig();
        var backend = rig.Backend;
        var aperture = Area((short)left, (short)top, 1920, 1080);
        int width = 1920 + left, height = 1088 + top;
        var desc = Nv12((uint)width, (uint)height, 2);
        var bytes = new byte[width * height * 3 / 2];
        void* source = null;
        void* staging = null;
        Nv12GpuTexture target = default;
        try
        {
            Assert.AreEqual(S_OK, Device_CreateTexture2D(backend.Device, in desc, out source));
            fixed (byte* data = bytes)
            {
                Context_UpdateSubresource(backend.Context, source, 0, null, data, (uint)width, 0);
                bytes[top * width + left] = 47;
                for (int row = 1080; row <= 1083; row++)
                    bytes[(top + row) * width + left + 1919] = (byte)(row - 1000);
                int uv = (height + top / 2) * width + left;
                bytes[uv] = 193;
                bytes[uv + 1] = 92;
                Context_UpdateSubresource(backend.Context, source, 1, null, data, (uint)width, 0);
            }

            Assert.IsFalse(target.TryCopyFrom(backend.Device, backend.Context, source, 2, aperture));
            Assert.IsTrue(target.Texture == null);
            Assert.IsTrue(target.TryCopyFrom(backend.Device, backend.Context, source, 1, aperture));
            Assert.AreEqual((1920u, 1088u, 1080u), (target.Width, target.Height, target.VisibleHeight));
            Assert.IsFalse(target.TryCopyFrom(backend.Device, backend.Context, target.Texture, 0, aperture));

            desc = Nv12() with { Usage = D3D11_USAGE_STAGING, CPUAccessFlags = D3D11_CPU_ACCESS_READ };
            Assert.AreEqual(S_OK, Device_CreateTexture2D(backend.Device, in desc, out staging));
            Context_CopyResource(backend.Context, staging, target.Texture);
            Assert.AreEqual(S_OK, Context_Map(backend.Context, staging, 0, D3D11_MAP_READ, 0, out var map));
            try
            {
                Assert.IsTrue(D3D11Backend.CanReadMappedRows(map, 1920, 1088 * 3 / 2));
                byte* p = (byte*)map.pData;
                Assert.AreEqual((byte)47, p[0]);
                for (int row = 1080; row <= 1083; row++)
                    Assert.AreEqual((byte)(row - 1000), p[row * map.RowPitch + 1919]);
                Assert.AreEqual((byte)193, p[1088 * map.RowPitch]);
                Assert.AreEqual((byte)92, p[1088 * map.RowPitch + 1]);
            }
            finally
            {
                Context_Unmap(backend.Context, staging, 0);
            }
        }
        finally
        {
            SafeRelease(ref staging);
            target.Dispose();
            SafeRelease(ref source);
        }
    }

    [TestMethod, TestCategory("HardwareGpu")]
    public void AbandonedSlotDoesNotReleaseAnUnownedKeyAndRetiresTheWholeGeneration()
    {
        using var rig = new TextureRig();
        using var first = rig.Next(1);
        for (ulong i = 2; i <= 4; i++) rig.Next(i).Dispose();

        SharedTextureTests.InjectResult(rig, first, 0x80);
        Assert.IsTrue(rig.NeedsResize());
        Assert.IsNull(rig.Pool.TakeLatest());
        Assert.IsFalse(rig.Publish(21));
        Assert.AreEqual(4L, rig.Pool.CurrentSequence);
        rig.Resize();
        using var next = rig.Next(22);
        Assert.IsGreaterThan(first.Epoch, next.Epoch);
        using var reader = rig.Open(next);
        rig.VerifyPixels(reader);
    }

    [TestMethod, TestCategory("HardwareGpu")]
    public void RejectedPublicationKeepsThePendingFrameAndReadKey()
    {
        using var rig = new TextureRig();
        using var small = new GfxSurface { Width = 16, Height = 12 };
        Assert.IsTrue(rig.Backend.CreateTexture(small));
        Assert.IsTrue(rig.Publish(1));
        lock (rig.Gate)
        {
            void* slot = (void*)Inspect.PointerValue(rig.Slots.GetValue(0)!, "Texture");
            Assert.IsFalse(rig.Pool.TryPublish(rig.Backend.Context, small.TexBgra, 16, 12, 2, 4, 32, 24, 2, out _));
            Assert.IsFalse(rig.Pool.TryPublish(rig.Backend.Context, small.TexBgra, 32, 24, 0, 0, 32, 24, 3, out _));
            Assert.IsFalse(rig.Pool.TryPublish(rig.Backend.Context, slot, 32, 24, 0, 0, 32, 24, 4, out _));
        }
        Assert.AreEqual(1L, rig.Pool.CurrentSequence);
        Assert.IsFalse(rig.NeedsResize());
        using var pending = rig.Pool.TakeLatest();
        Assert.IsNotNull(pending);
        using var reader = rig.Open(pending);
        rig.VerifyPixels(reader);
    }

    [TestMethod, TestCategory("HardwareGpu")]
    public void SixtyPoolLifetimesReturnAllSlotsHandlesAndDeviceReferences()
    {
        int baseline = Volatile.Read(ref SharedTexturePool.LiveSlots);
        for (int round = 0; round < 60; round++)
        {
            using (var rig = new TextureRig())
            {
                using var old = rig.Next(1);
                using var witness = new HandleWitness(old.TextureHandle.DangerousGetHandle());
                rig.Resize();
                using (var read = rig.Open(old)) rig.VerifyPixels(read);
                old.Dispose();
                witness.AssertClosed();

                using var frame = rig.Next(2);
                using var duplicate = new HandleWitness(frame.TextureHandle.DangerousGetHandle());
                rig.Pool.ResetDevice(rig.Backend.AdapterLuid);
                Assert.AreEqual(baseline, Volatile.Read(ref SharedTexturePool.LiveSlots));
                Assert.IsNull(rig.Pool.TakeLatest());
                using (var read = rig.Open(frame)) rig.VerifyPixels(read);
                frame.Dispose();
                duplicate.AssertClosed();

                rig.Resize();
                using var current = rig.Next(3);
                Assert.IsGreaterThan(frame.Epoch, current.Epoch);
                using var reader = rig.Open(current);
                rig.VerifyPixels(reader);
            }
            Assert.AreEqual(baseline, Volatile.Read(ref SharedTexturePool.LiveSlots), $"Round {round}");
        }
    }

    [TestMethod, TestCategory("HardwareGpu")]
    public void SurfaceDisposeClearsDecodersHistoryAndAllDirtyState()
    {
        using var rig = new TextureRig();
        using var s = new GfxSurface
        {
            Width = 32, Height = 24, SharedV1Stream = true, CpuMirror = new byte[32 * 24 * 4],
            CpuStride = 128, MainDecoder = new(), AuxDecoder = new(), HevcDecoder = new()
        };
        Assert.IsTrue(rig.Backend.CreateTexture(s));
        Assert.IsTrue(s.MainNv12.Ensure(rig.Backend.Device, 32, 32));
        Assert.IsTrue(s.AuxNv12.Ensure(rig.Backend.Device, 32, 32));
        Assert.IsTrue(s.HevcNv12.Ensure(rig.Backend.Device, 32, 32));
        rig.Backend.Fill(s, 0xFF123456, [new(1, 2, 31, 23)]);
        Assert.AreEqual(1, s.FrameDirtyCount);
        s.FrameDirtyFull = true;
        s.Dispose();
        s.Dispose();
        Assert.IsNull(s.SharedV1Stream);
        Assert.IsTrue(s.MainDecoder == null && s.AuxDecoder == null && s.HevcDecoder == null);
        Assert.IsTrue(s.MainNv12.Texture == null && s.AuxNv12.Texture == null && s.HevcNv12.Texture == null);
        Assert.IsTrue(s.CpuMirror == null && s.CpuStride == 0);
        Assert.IsFalse(s.HasContent || s.GpuAheadValid || s.FrameDirtyFull);
        Assert.AreEqual(default, s.GpuAheadBox);
        Assert.AreEqual(0, s.FrameDirtyCount);
        Assert.IsTrue(s.FrameDirty.All(r => r == default));
        Assert.AreEqual((int.MaxValue, int.MaxValue, 0, 0), (s.PaintMinX, s.PaintMinY, s.PaintMaxX, s.PaintMaxY));
    }

    [TestMethod, TestCategory("HardwareGpu")]
    public void InvalidMapAndShortCpuWindowsAreRejected()
    {
        D3D11_MAPPED_SUBRESOURCE map = new() { RowPitch = 32 };
        Assert.IsFalse(D3D11Backend.CanReadMappedRows(map, 32, 1));
        byte* row = stackalloc byte[32];
        map.pData = row;
        Assert.IsFalse(D3D11Backend.CanReadMappedRows(map, 33, 1));
        Assert.IsTrue(D3D11Backend.CanReadMappedRows(map, 32, 1));
        map.pData = (void*)(nuint.MaxValue - 31);
        Assert.IsFalse(D3D11Backend.CanReadMappedRows(map, 32, 2));

        using var rig = new TextureRig();
        using var s = new GfxSurface
        {
            Width = 8, Height = 8, CpuStride = 32, CpuMirror = new byte[255],
            PixelFormat = GfxSurfacePixelFormat.Xrgb8888
        };
        Assert.IsTrue(rig.Backend.CreateTexture(s));
        HvRdpRect full = new(int.MinValue, int.MinValue, int.MaxValue, int.MaxValue);
        Assert.IsFalse(rig.Backend.ReadbackRectToCpuLocked(s, full));
        rig.Backend.UploadCpuRectLocked(s, full);
        Assert.IsFalse(s.CpuMirror.AsSpan().ContainsAnyExcept((byte)0));
        s.CpuMirror = new byte[256];
        s.CpuStride = -1;
        Assert.IsFalse(rig.Backend.ReadbackRectToCpuLocked(s, full));
        s.CpuStride = 32;
        Assert.IsTrue(rig.Backend.ReadbackRectToCpuLocked(s, full));
        Assert.IsTrue(rig.Backend.SurfaceLooksTransitionalBlackLocked(s));
    }

    [TestMethod, TestCategory("HardwareGpu")]
    public void DisjointSelfCopyUsesScratchAndPreservesOutsidePixels()
    {
        using var rig = new TextureRig();
        using var s = new GfxSurface { Width = 32, Height = 24 };
        var backend = rig.Backend;
        Assert.IsTrue(backend.CreateTexture(s));
        HvRdpRect source = new(0, 0, 8, 8);
        backend.Fill(s, 0xFF112233, [source]);
        Assert.IsTrue(backend.TryCopy(s, s, source, [(16, 0), (30, 23)], false));
        Assert.IsTrue(s.TexMoveScratch != null);
        Assert.IsTrue(backend.EnsureCpuMirrorLocked(s, new(0, 0, 32, 24), true));
        Assert.IsNotNull(s.CpuMirror);
        Assert.AreEqual(0xFF112233u, BitConverter.ToUInt32(s.CpuMirror, 16 * 4));
        Assert.AreEqual(0xFF000000u, BitConverter.ToUInt32(s.CpuMirror, 24 * 4));
        Assert.AreEqual(0xFF112233u, BitConverter.ToUInt32(s.CpuMirror, 23 * s.CpuStride + 31 * 4));
    }

    [TestMethod, TestCategory("HardwareGpu")]
    public void FailedCanvasViewRollsBackNewViewsAndPreservesExistingOnes()
    {
        using var rig = new TextureRig();
        var backend = rig.Backend;
        static GfxSurface Surface() => new()
        {
            Width = 32, Height = 24, SourceWidth = 32, SourceHeight = 24,
            TargetWidth = 32, TargetHeight = 24, HasContent = true
        };
        using var canvas = Surface();
        using var first = Surface();
        using var second = Surface();
        using var invalid = Surface();
        Assert.IsTrue(backend.CreateTexture(first));
        Assert.IsTrue(backend.CreateTexture(second));
        Assert.IsTrue(backend.RenderCanvas(canvas, first, [first], 0, 24) == null);
        Assert.IsTrue(canvas.TexBgra == null && canvas.RtvBgra == null && first.SrvBgra == null);
        Assert.IsTrue(backend.RenderCanvas(canvas, first, [first], 32, 24) != null);
        void* existing = first.SrvBgra;
        Assert.IsTrue(existing != null);

        // 仅用于渲染的纹理不能创建 SRV，强制在第二张映射已完成后回滚。
        D3D11_TEXTURE2D_DESC desc = new()
        {
            Width = 32, Height = 24, MipLevels = 1, ArraySize = 1, SampleDesc = new() { Count = 1 },
            Format = DXGI_FORMAT_B8G8R8A8_UNORM, BindFlags = D3D11_BIND_RENDER_TARGET
        };
        Assert.AreEqual(S_OK, Device_CreateTexture2D(backend.Device, in desc, out invalid.TexBgra));
        Assert.IsTrue(backend.RenderCanvas(canvas, first, [first, second, invalid], 32, 24) == null);
        Assert.IsTrue(canvas.TexBgra == null && canvas.RtvBgra == null);
        Assert.IsTrue(first.SrvBgra == existing && second.SrvBgra == null && invalid.SrvBgra == null);
        Assert.IsTrue(backend.RenderCanvas(canvas, first, [first, second], 32, 24) != null);
        Assert.IsTrue(second.SrvBgra != null);
    }
}

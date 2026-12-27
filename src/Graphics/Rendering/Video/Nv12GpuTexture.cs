using static HvRDP.Graphics.D3D11ComInterop;

namespace HvRDP.Graphics;

internal unsafe struct Nv12GpuTexture
{
    public void* Texture;
    public void* SrvY;
    public void* SrvUV;
    public uint Width;
    public uint Height;
    public uint VisibleWidth;
    public uint VisibleHeight;
    private void* _device; // 借用标识，纹理本身持有设备引用。

    internal readonly record struct CopyPlan(D3D11_BOX SourceBox, uint VisibleWidth, uint VisibleHeight)
    {
        internal uint Width => SourceBox.Right - SourceBox.Left;
        internal uint Height => SourceBox.Bottom - SourceBox.Top;
        internal bool WholeSource => SourceBox.Left == 0 && SourceBox.Top == 0;
    }

    private static bool ValidStorage(uint width, uint height) =>
        width is > 0 and <= int.MaxValue && height is > 0 and <= int.MaxValue &&
        ((width | height) & 1) == 0;

    // 输出类型变更时读取一次。仅属性缺失可以回退到整层。
    internal static bool TryReadMinimumDisplayAperture(void* mediaType, out MFVideoArea? aperture, out int hr)
    {
        aperture = null;
        if (mediaType == null)
        {
            hr = E_FAIL;
            return false;
        }
        hr = Attributes_GetBlobSize(mediaType, MF_MT_MINIMUM_DISPLAY_APERTURE, out uint size);
        if (hr == MF_E_ATTRIBUTENOTFOUND) return true;
        if (Failed(hr) || size != sizeof(MFVideoArea)) return false;

        MFVideoArea area = default;
        hr = Attributes_GetBlob(mediaType, MF_MT_MINIMUM_DISPLAY_APERTURE,
            new Span<byte>(&area, sizeof(MFVideoArea)), out uint written);
        if (Failed(hr) || written != size) return false;
        aperture = area;
        return true;
    }

    internal static bool TryPlanNv12Copy(in D3D11_TEXTURE2D_DESC source, uint subresource,
        MFVideoArea? minimumDisplayAperture, out CopyPlan plan)
    {
        plan = default;
        if (source.Format != DXGI_FORMAT_NV12 || source.MipLevels != 1 ||
            subresource >= source.ArraySize || source.SampleDesc.Count != 1 ||
            source.SampleDesc.Quality != 0 || !ValidStorage(source.Width, source.Height))
            return false;

        // 只移动原点，保留右侧和底部编码数据。AVC444 v1 的 1080 行画面
        // 还会读取第 1080..1083 行，不能按可见高度截断辅助纹理。
        D3D11_BOX box = new() { Right = source.Width, Bottom = source.Height, Back = 1 };
        uint visibleWidth = source.Width, visibleHeight = source.Height;
        if (minimumDisplayAperture is { } area)
        {
            int x = area.OffsetX.Value, y = area.OffsetY.Value;
            if (area.OffsetX.Fract != 0 || area.OffsetY.Fract != 0 || x < 0 || y < 0 ||
                ((x | y) & 1) != 0 || area.Width <= 0 || area.Height <= 0 ||
                (long)x + area.Width > source.Width || (long)y + area.Height > source.Height)
                return false;

            box.Left = (uint)x;
            box.Top = (uint)y;
            visibleWidth = (uint)area.Width;
            visibleHeight = (uint)area.Height;
        }

        plan = new(box, visibleWidth, visibleHeight);
        return true;
    }

    // 调用方应先确认 GetSubresourceIndex 成功，并保持源样本存活到复制提交。
    internal bool TryCopyFrom(void* device, void* context, void* source, uint subresource,
        MFVideoArea? minimumDisplayAperture)
    {
        if (source == null || source == Texture || context == null || device == null)
            return false;

        Texture2D_GetDesc(source, out var desc);
        if (!TryPlanNv12Copy(desc, subresource, minimumDisplayAperture, out var plan) ||
            !Ensure(device, plan.Width, plan.Height))
            return false;

        var box = plan.SourceBox;
        Context_CopySubresourceRegion(context, Texture, 0, 0, 0, 0, source, subresource,
            plan.WholeSource ? null : &box);
        VisibleWidth = plan.VisibleWidth;
        VisibleHeight = plan.VisibleHeight;
        return true;
    }

    public bool Ensure(void* d3dDevice, uint width, uint height)
    {
        if (d3dDevice == null || !ValidStorage(width, height))
        {
            Dispose();
            return false;
        }

        if (Texture != null && SrvY != null && SrvUV != null && _device == d3dDevice &&
            Width == width && Height == height)
        {
            VisibleWidth = width;
            VisibleHeight = height;
            return true;
        }

        Dispose();

        D3D11_TEXTURE2D_DESC td = new()
        {
            Width = width,
            Height = height,
            MipLevels = 1,
            ArraySize = 1,
            Format = DXGI_FORMAT_NV12,
            SampleDesc = new DXGI_SAMPLE_DESC { Count = 1, Quality = 0 },
            Usage = D3D11_USAGE_DEFAULT,
            BindFlags = D3D11_BIND_SHADER_RESOURCE,
            CPUAccessFlags = 0,
            MiscFlags = 0,
        };

        D3D11_SHADER_RESOURCE_VIEW_DESC srvDesc = new()
        {
            Format = DXGI_FORMAT_R8_UNORM,
            ViewDimension = D3D11_SRV_DIMENSION_TEXTURE2D,
            Texture2D = new D3D11_TEX2D_SRV { MostDetailedMip = 0, MipLevels = 1 },
        };

        try
        {
            if (Failed(Device_CreateTexture2D(d3dDevice, in td, out Texture)) || Texture == null ||
                Failed(Device_CreateShaderResourceView(d3dDevice, Texture, &srvDesc, out SrvY)) || SrvY == null)
                return false;

            srvDesc.Format = DXGI_FORMAT_R8G8_UNORM;
            if (Failed(Device_CreateShaderResourceView(d3dDevice, Texture, &srvDesc, out SrvUV)) || SrvUV == null)
                return false;

            Width = VisibleWidth = width;
            Height = VisibleHeight = height;
            _device = d3dDevice;
            return true;
        }
        finally
        {
            if (_device == null) Dispose();
        }
    }

    public void Dispose()
    {
        SafeRelease(ref SrvUV);
        SafeRelease(ref SrvY);
        SafeRelease(ref Texture);
        _device = null;
        Width = VisibleWidth = 0;
        Height = VisibleHeight = 0;
    }
}

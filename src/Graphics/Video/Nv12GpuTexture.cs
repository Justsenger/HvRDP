using static HvRDP.Graphics.D3D11ComInterop;

namespace HvRDP.Graphics;

internal unsafe struct Nv12GpuTexture
{
    public void* Texture;
    public void* SrvY;
    public void* SrvUV;
    public uint Width;
    public uint Height;

    public bool Ensure(void* d3dDevice, uint width, uint height)
    {
        if (Texture != null && Width == width && Height == height)
            return true;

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

        if (Failed(Device_CreateTexture2D(d3dDevice, in td, out Texture)) || Texture == null)
            return false;

        D3D11_SHADER_RESOURCE_VIEW_DESC srvDesc = new()
        {
            Format = DXGI_FORMAT_R8_UNORM,
            ViewDimension = D3D11_SRV_DIMENSION_TEXTURE2D,
            Texture2D = new D3D11_TEX2D_SRV { MostDetailedMip = 0, MipLevels = 1 },
        };

        if (Failed(Device_CreateShaderResourceView(d3dDevice, Texture, &srvDesc, out SrvY)) || SrvY == null)
        {
            Dispose();
            return false;
        }

        srvDesc.Format = DXGI_FORMAT_R8G8_UNORM;
        if (Failed(Device_CreateShaderResourceView(d3dDevice, Texture, &srvDesc, out SrvUV)) || SrvUV == null)
        {
            Dispose();
            return false;
        }

        Width = width;
        Height = height;
        return true;
    }

    public void Dispose()
    {
        SafeRelease(ref SrvUV);
        SafeRelease(ref SrvY);
        SafeRelease(ref Texture);
        Width = 0;
        Height = 0;
    }
}

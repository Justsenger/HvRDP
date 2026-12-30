using System.Runtime.InteropServices;

namespace HvRDP.Graphics;

internal static unsafe partial class D3D11ComInterop
{
    [StructLayout(LayoutKind.Sequential)]
    internal struct DXGI_RATIONAL
    {
        public uint Numerator;
        public uint Denominator;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct D3D11_VIDEO_DECODER_DESC
    {
        public Guid Guid;
        public uint SampleWidth;
        public uint SampleHeight;
        public uint OutputFormat;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct D3D11_VIDEO_DECODER_CONFIG
    {
        public Guid guidConfigBitstreamEncryption;
        public Guid guidConfigMBcontrolEncryption;
        public Guid guidConfigResidDiffEncryption;
        public uint ConfigBitstreamRaw;
        public uint ConfigMBcontrolRasterOrder;
        public uint ConfigResidDiffHost;
        public uint ConfigSpatialResid8;
        public uint ConfigResid8Subtraction;
        public uint ConfigSpatialHost8or9Clipping;
        public uint ConfigSpatialResidInterleaved;
        public uint ConfigIntraResidUnsigned;
        public uint ConfigResidDiffAccelerator;
        public uint ConfigHostInverseScan;
        public uint ConfigSpecificIDCT;
        public uint Config4GroupedCoefs;
        public ushort ConfigMinRenderTargetBuffCount;
        public ushort ConfigDecoderSpecific;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct DXGI_SAMPLE_DESC
    {
        public uint Count;
        public uint Quality;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct D3D11_TEXTURE2D_DESC
    {
        public uint Width;
        public uint Height;
        public uint MipLevels;
        public uint ArraySize;
        public uint Format;
        public DXGI_SAMPLE_DESC SampleDesc;
        public uint Usage;
        public uint BindFlags;
        public uint CPUAccessFlags;
        public uint MiscFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct D3D11_BUFFER_DESC
    {
        public uint ByteWidth;
        public uint Usage;
        public uint BindFlags;
        public uint CPUAccessFlags;
        public uint MiscFlags;
        public uint StructureByteStride;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct D3D11_RASTERIZER_DESC
    {
        public int FillMode;
        public int CullMode;
        public int FrontCounterClockwise;
        public int DepthBias;
        public float DepthBiasClamp;
        public float SlopeScaledDepthBias;
        public int DepthClipEnable;
        public int ScissorEnable;
        public int MultisampleEnable;
        public int AntialiasedLineEnable;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct D3D11_TEX2D_SRV
    {
        public uint MostDetailedMip;
        public uint MipLevels;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct D3D11_SHADER_RESOURCE_VIEW_DESC
    {
        public uint Format;
        public uint ViewDimension;
        public D3D11_TEX2D_SRV Texture2D;
        public ulong ReservedTail; // Ensures union capacity matches largest SRV union arm (24 bytes total)
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct D3D11_VIEWPORT
    {
        public float TopLeftX;
        public float TopLeftY;
        public float Width;
        public float Height;
        public float MinDepth;
        public float MaxDepth;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct D3D11_BOX
    {
        public uint Left;
        public uint Top;
        public uint Front;
        public uint Right;
        public uint Bottom;
        public uint Back;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct D3D11_MAPPED_SUBRESOURCE
    {
        public void* pData;
        public uint RowPitch;
        public uint DepthPitch;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct GfxParamsCB
    {
        public uint DstLeft;
        public uint DstTop;
        public uint DstRight;
        public uint DstBottom;
        public uint SurfW;
        public uint SurfH;
        public uint ExtraZ;
        public uint ExtraW;
    }

    // ID3D10Multithread

    public static void Multithread_SetProtected(void* mt, bool enabled)
        => _ = ((delegate* unmanaged[Stdcall]<void*, int, int>)Vtbl(mt)[5])(mt, enabled ? 1 : 0);

    internal static bool Multithread_GetProtected(void* mt)
        => ((delegate* unmanaged[Stdcall]<void*, int>)Vtbl(mt)[6])(mt) != 0;

    // ID3D11Device / ID3D11Device1

    public static int Device_CreateBuffer(void* dev, in D3D11_BUFFER_DESC desc, out void* buffer)
    {
        D3D11_BUFFER_DESC d = desc;
        void* p = null;
        int hr = ((delegate* unmanaged[Stdcall]<void*, D3D11_BUFFER_DESC*, void*, void**, int>)Vtbl(dev)[3])(dev, &d, null, &p);
        buffer = p;
        return hr;
    }

    public static uint Device_GetCreationFlags(void* dev) =>
        ((delegate* unmanaged[Stdcall]<void*, uint>)Vtbl(dev)[38])(dev);

    public static int Device_GetDeviceRemovedReason(void* dev) =>
        ((delegate* unmanaged[Stdcall]<void*, int>)Vtbl(dev)[39])(dev);

    public static int Device_CreateTexture2D(void* dev, in D3D11_TEXTURE2D_DESC desc, out void* texture)
    {
        D3D11_TEXTURE2D_DESC d = desc;
        void* p = null;
        int hr = ((delegate* unmanaged[Stdcall]<void*, D3D11_TEXTURE2D_DESC*, void*, void**, int>)Vtbl(dev)[5])(dev, &d, null, &p);
        texture = p;
        return hr;
    }

    public static int Device_CreateShaderResourceView(void* dev, void* resource, D3D11_SHADER_RESOURCE_VIEW_DESC* desc, out void* srv)
    {
        void* p = null;
        int hr = ((delegate* unmanaged[Stdcall]<void*, void*, D3D11_SHADER_RESOURCE_VIEW_DESC*, void**, int>)Vtbl(dev)[7])(dev, resource, desc, &p);
        srv = p;
        return hr;
    }

    public static int Device_CreateRenderTargetView(void* dev, void* resource, out void* rtv)
    {
        void* p = null;
        int hr = ((delegate* unmanaged[Stdcall]<void*, void*, void*, void**, int>)Vtbl(dev)[9])(dev, resource, null, &p);
        rtv = p;
        return hr;
    }

    public static int Device_CreateVertexShader(void* dev, ReadOnlySpan<byte> bytecode, out void* vs)
    {
        void* p = null;
        fixed (byte* ptr = bytecode)
        {
            int hr = ((delegate* unmanaged[Stdcall]<void*, byte*, nuint, void*, void**, int>)Vtbl(dev)[12])(dev, ptr, (nuint)bytecode.Length, null, &p);
            vs = p;
            return hr;
        }
    }

    public static int Device_CreatePixelShader(void* dev, ReadOnlySpan<byte> bytecode, out void* ps)
    {
        void* p = null;
        fixed (byte* ptr = bytecode)
        {
            int hr = ((delegate* unmanaged[Stdcall]<void*, byte*, nuint, void*, void**, int>)Vtbl(dev)[15])(dev, ptr, (nuint)bytecode.Length, null, &p);
            ps = p;
            return hr;
        }
    }

    public static int Device_CreateRasterizerState(void* dev, in D3D11_RASTERIZER_DESC desc, out void* rs)
    {
        D3D11_RASTERIZER_DESC d = desc;
        void* p = null;
        int hr = ((delegate* unmanaged[Stdcall]<void*, D3D11_RASTERIZER_DESC*, void**, int>)Vtbl(dev)[22])(dev, &d, &p);
        rs = p;
        return hr;
    }

    public static int Device1_OpenSharedResource1(void* dev1, nint ntHandle, in Guid iid, out void* resource)
    {
        Guid local = iid;
        void* p = null;
        int hr = ((delegate* unmanaged[Stdcall]<void*, nint, Guid*, void**, int>)Vtbl(dev1)[48])(dev1, ntHandle, &local, &p);
        resource = p;
        return hr;
    }

    // ID3D11DeviceChild::GetDevice returns an owned reference.
    internal static void DeviceChild_GetDevice(void* child, out void* device)
    {
        void* p = null;
        ((delegate* unmanaged[Stdcall]<void*, void**, void>)Vtbl(child)[3])(child, &p);
        device = p;
    }

    public static void Texture2D_GetDesc(void* tex, out D3D11_TEXTURE2D_DESC desc)
    {
        D3D11_TEXTURE2D_DESC d = default;
        ((delegate* unmanaged[Stdcall]<void*, D3D11_TEXTURE2D_DESC*, void>)Vtbl(tex)[10])(tex, &d);
        desc = d;
    }

    // ID3D11VideoDevice

    public static uint VideoDevice_GetVideoDecoderProfileCount(void* vdev)
        => ((delegate* unmanaged[Stdcall]<void*, uint>)Vtbl(vdev)[11])(vdev);

    public static int VideoDevice_GetVideoDecoderProfile(void* vdev, uint index, out Guid profile)
    {
        Guid g = default;
        int hr = ((delegate* unmanaged[Stdcall]<void*, uint, Guid*, int>)Vtbl(vdev)[12])(vdev, index, &g);
        profile = g;
        return hr;
    }

    internal static int VideoDevice_CheckVideoDecoderFormat(void* vdev, in Guid profile, uint format, out bool supported)
    {
        Guid g = profile;
        int value = 0;
        int hr = ((delegate* unmanaged[Stdcall]<void*, Guid*, uint, int*, int>)Vtbl(vdev)[13])(vdev, &g, format, &value);
        supported = Succeeded(hr) && value != 0;
        return hr;
    }

    internal static int VideoDevice_GetVideoDecoderConfigCount(void* vdev, in D3D11_VIDEO_DECODER_DESC desc, out uint count)
    {
        D3D11_VIDEO_DECODER_DESC d = desc;
        uint n = 0;
        int hr = ((delegate* unmanaged[Stdcall]<void*, D3D11_VIDEO_DECODER_DESC*, uint*, int>)Vtbl(vdev)[14])(vdev, &d, &n);
        count = n;
        return hr;
    }

    internal static int VideoDevice_GetVideoDecoderConfig(void* vdev, in D3D11_VIDEO_DECODER_DESC desc, uint index,
        out D3D11_VIDEO_DECODER_CONFIG config)
    {
        D3D11_VIDEO_DECODER_DESC d = desc;
        D3D11_VIDEO_DECODER_CONFIG c = default;
        int hr = ((delegate* unmanaged[Stdcall]<void*, D3D11_VIDEO_DECODER_DESC*, uint, D3D11_VIDEO_DECODER_CONFIG*, int>)
            Vtbl(vdev)[15])(vdev, &d, index, &c);
        config = c;
        return hr;
    }

    internal static int VideoDevice1_GetVideoDecoderCaps(void* vdev1, in Guid profile, uint width, uint height,
        in DXGI_RATIONAL frameRate, uint bitRate, Guid* cryptoType, out uint decoderCaps)
    {
        Guid g = profile;
        DXGI_RATIONAL rate = frameRate;
        uint caps = 0;
        int hr = ((delegate* unmanaged[Stdcall]<void*, Guid*, uint, uint, DXGI_RATIONAL*, uint, Guid*, uint*, int>)
            Vtbl(vdev1)[21])(vdev1, &g, width, height, &rate, bitRate, cryptoType, &caps);
        decoderCaps = Succeeded(hr) ? caps : 0;
        return hr;
    }

    // ID3D11DeviceContext

    public static void Context_VSSetConstantBuffers(void* ctx, uint startSlot, uint numBuffers, void** buffers)
        => ((delegate* unmanaged[Stdcall]<void*, uint, uint, void**, void>)Vtbl(ctx)[7])(ctx, startSlot, numBuffers, buffers);

    public static void Context_PSSetShaderResources(void* ctx, uint startSlot, uint numViews, void** srvs)
        => ((delegate* unmanaged[Stdcall]<void*, uint, uint, void**, void>)Vtbl(ctx)[8])(ctx, startSlot, numViews, srvs);

    public static void Context_PSSetShader(void* ctx, void* ps)
        => ((delegate* unmanaged[Stdcall]<void*, void*, void*, uint, void>)Vtbl(ctx)[9])(ctx, ps, null, 0);

    public static void Context_VSSetShader(void* ctx, void* vs)
        => ((delegate* unmanaged[Stdcall]<void*, void*, void*, uint, void>)Vtbl(ctx)[11])(ctx, vs, null, 0);

    public static void Context_Draw(void* ctx, uint vertexCount, uint startVertexLocation)
        => ((delegate* unmanaged[Stdcall]<void*, uint, uint, void>)Vtbl(ctx)[13])(ctx, vertexCount, startVertexLocation);

    public static int Context_Map(void* ctx, void* resource, uint subresource, uint mapType, uint mapFlags, out D3D11_MAPPED_SUBRESOURCE mapped)
    {
        D3D11_MAPPED_SUBRESOURCE m = default;
        int hr = ((delegate* unmanaged[Stdcall]<void*, void*, uint, uint, uint, D3D11_MAPPED_SUBRESOURCE*, int>)Vtbl(ctx)[14])(ctx, resource, subresource, mapType, mapFlags, &m);
        mapped = m;
        return hr;
    }

    public static void Context_Unmap(void* ctx, void* resource, uint subresource)
        => ((delegate* unmanaged[Stdcall]<void*, void*, uint, void>)Vtbl(ctx)[15])(ctx, resource, subresource);

    public static void Context_PSSetConstantBuffers(void* ctx, uint startSlot, uint numBuffers, void** buffers)
        => ((delegate* unmanaged[Stdcall]<void*, uint, uint, void**, void>)Vtbl(ctx)[16])(ctx, startSlot, numBuffers, buffers);

    public static void Context_IASetPrimitiveTopology(void* ctx, uint topology)
        => ((delegate* unmanaged[Stdcall]<void*, uint, void>)Vtbl(ctx)[24])(ctx, topology);

    public static void Context_OMSetRenderTargets(void* ctx, uint numViews, void** rtvs, void* dsv)
        => ((delegate* unmanaged[Stdcall]<void*, uint, void**, void*, void>)Vtbl(ctx)[33])(ctx, numViews, rtvs, dsv);

    public static void Context_RSSetState(void* ctx, void* rs)
        => ((delegate* unmanaged[Stdcall]<void*, void*, void>)Vtbl(ctx)[43])(ctx, rs);

    public static void Context_RSSetViewports(void* ctx, in D3D11_VIEWPORT viewport)
    {
        D3D11_VIEWPORT vp = viewport;
        ((delegate* unmanaged[Stdcall]<void*, uint, D3D11_VIEWPORT*, void>)Vtbl(ctx)[44])(ctx, 1, &vp);
    }

    public static void Context_CopySubresourceRegion(
        void* ctx,
        void* dstResource,
        uint dstSubresource,
        uint dstX,
        uint dstY,
        uint dstZ,
        void* srcResource,
        uint srcSubresource,
        D3D11_BOX* srcBox)
        => ((delegate* unmanaged[Stdcall]<void*, void*, uint, uint, uint, uint, void*, uint, D3D11_BOX*, void>)Vtbl(ctx)[46])(
            ctx, dstResource, dstSubresource, dstX, dstY, dstZ, srcResource, srcSubresource, srcBox);

    public static void Context_CopyResource(void* ctx, void* dstResource, void* srcResource)
        => ((delegate* unmanaged[Stdcall]<void*, void*, void*, void>)Vtbl(ctx)[47])(ctx, dstResource, srcResource);

    public static void Context_UpdateSubresource(void* ctx, void* dstResource, uint dstSubresource, D3D11_BOX* dstBox, void* srcData, uint srcRowPitch, uint srcDepthPitch)
        => ((delegate* unmanaged[Stdcall]<void*, void*, uint, D3D11_BOX*, void*, uint, uint, void>)Vtbl(ctx)[48])(
            ctx, dstResource, dstSubresource, dstBox, srcData, srcRowPitch, srcDepthPitch);

    public static void Context_ClearRenderTargetView(void* ctx, void* rtv, float r, float g, float b, float a)
    {
        float* clr = stackalloc float[4] { r, g, b, a };
        ((delegate* unmanaged[Stdcall]<void*, void*, float*, void>)Vtbl(ctx)[50])(ctx, rtv, clr);
    }

    public static void Context_ClearState(void* ctx)
        => ((delegate* unmanaged[Stdcall]<void*, void>)Vtbl(ctx)[110])(ctx);

    public static void Context_Flush(void* ctx)
        => ((delegate* unmanaged[Stdcall]<void*, void>)Vtbl(ctx)[111])(ctx);
}

using System.Runtime.InteropServices;

namespace HvRDP.Graphics;

internal static unsafe partial class D3D11ComInterop
{
    [StructLayout(LayoutKind.Sequential)]
    internal struct Luid
    {
        public uint LowPart;
        public int HighPart;

        public long ToInt64() => ((long)HighPart << 32) | LowPart;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Win32Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct DXGI_ADAPTER_DESC
    {
        public fixed ushort Description[128];
        public uint VendorId;
        public uint DeviceId;
        public uint SubSysId;
        public uint Revision;
        public nuint DedicatedVideoMemory;
        public nuint DedicatedSystemMemory;
        public nuint SharedSystemMemory;
        public Luid AdapterLuid;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct DXGI_ADAPTER_DESC1
    {
        public fixed ushort Description[128];
        public uint VendorId;
        public uint DeviceId;
        public uint SubSysId;
        public uint Revision;
        public nuint DedicatedVideoMemory;
        public nuint DedicatedSystemMemory;
        public nuint SharedSystemMemory;
        public Luid AdapterLuid;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct DXGI_OUTPUT_DESC
    {
        public fixed ushort DeviceName[32];
        public Win32Rect DesktopCoordinates;
        public int AttachedToDesktop;
        public int Rotation;
        public nint Monitor;
    }

    // DXGI

    public static int Resource1_CreateSharedHandle(void* res1, uint access, out nint handle)
    {
        nint h = 0;
        int hr = ((delegate* unmanaged[Stdcall]<void*, void*, uint, void*, nint*, int>)Vtbl(res1)[13])(res1, null, access, null, &h);
        handle = h;
        return hr;
    }

    public static int KeyedMutex_AcquireSync(void* mutex, ulong key, uint milliseconds)
        => ((delegate* unmanaged[Stdcall]<void*, ulong, uint, int>)Vtbl(mutex)[8])(mutex, key, milliseconds);

    public static int KeyedMutex_ReleaseSync(void* mutex, ulong key)
        => ((delegate* unmanaged[Stdcall]<void*, ulong, int>)Vtbl(mutex)[9])(mutex, key);

    public static int DxgiDevice_GetAdapter(void* dxgiDev, out void* adapter)
    {
        void* p = null;
        int hr = ((delegate* unmanaged[Stdcall]<void*, void**, int>)Vtbl(dxgiDev)[7])(dxgiDev, &p);
        adapter = p;
        return hr;
    }

    public static int Factory1_EnumAdapters1(void* factory, uint index, out void* adapter1)
    {
        void* p = null;
        int hr = ((delegate* unmanaged[Stdcall]<void*, uint, void**, int>)Vtbl(factory)[12])(factory, index, &p);
        adapter1 = p;
        return hr;
    }

    public static int Adapter_EnumOutputs(void* adapter, uint index, out void* output)
    {
        void* p = null;
        int hr = ((delegate* unmanaged[Stdcall]<void*, uint, void**, int>)Vtbl(adapter)[7])(adapter, index, &p);
        output = p;
        return hr;
    }

    public static int Adapter_GetDesc(void* adapter, out DXGI_ADAPTER_DESC desc)
    {
        DXGI_ADAPTER_DESC d = default;
        int hr = ((delegate* unmanaged[Stdcall]<void*, DXGI_ADAPTER_DESC*, int>)Vtbl(adapter)[8])(adapter, &d);
        desc = d;
        return hr;
    }

    public static int Adapter1_GetDesc1(void* adapter1, out DXGI_ADAPTER_DESC1 desc)
    {
        DXGI_ADAPTER_DESC1 d = default;
        int hr = ((delegate* unmanaged[Stdcall]<void*, DXGI_ADAPTER_DESC1*, int>)Vtbl(adapter1)[10])(adapter1, &d);
        desc = d;
        return hr;
    }

    public static int Output_GetDesc(void* output, out DXGI_OUTPUT_DESC desc)
    {
        DXGI_OUTPUT_DESC d = default;
        int hr = ((delegate* unmanaged[Stdcall]<void*, DXGI_OUTPUT_DESC*, int>)Vtbl(output)[7])(output, &d);
        desc = d;
        return hr;
    }

    // Hardware adapter selection & profile queries

    /// <summary>
    /// Prefers the hardware GPU driving the primary desktop monitor (containing origin 0,0),
    /// then any attached display hardware GPU, then any non-software hardware GPU, avoiding headless secondary eGPU copies.
    /// </summary>
    public static void* PickDisplayHardwareAdapter()
    {
        if (Failed(CreateDXGIFactory1(out void* factory)) || factory == null)
            return null;

        void* best = null;
        int bestTier = 0;

        for (uint i = 0; ; i++)
        {
            if (Failed(Factory1_EnumAdapters1(factory, i, out void* adapter)) || adapter == null)
                break;

            if (Failed(Adapter1_GetDesc1(adapter, out DXGI_ADAPTER_DESC1 desc)) ||
                (desc.Flags & DXGI_ADAPTER_FLAG_SOFTWARE) != 0)
            {
                SafeRelease(ref adapter);
                continue;
            }

            int tier = 1;
            for (uint j = 0; ; j++)
            {
                if (Failed(Adapter_EnumOutputs(adapter, j, out void* output)) || output == null)
                    break;

                if (Succeeded(Output_GetDesc(output, out DXGI_OUTPUT_DESC odesc)) && odesc.AttachedToDesktop != 0)
                {
                    if (odesc.DesktopCoordinates.Left <= 0 && odesc.DesktopCoordinates.Right > 0 &&
                        odesc.DesktopCoordinates.Top <= 0 && odesc.DesktopCoordinates.Bottom > 0)
                    {
                        tier = 3;
                    }
                    else if (tier < 2)
                    {
                        tier = 2;
                    }
                }

                SafeRelease(ref output);
                if (tier == 3)
                    break;
            }

            if (tier > bestTier)
            {
                SafeRelease(ref best);
                best = adapter;
                bestTier = tier;
            }
            else
            {
                SafeRelease(ref adapter);
            }

            if (bestTier == 3)
                break;
        }

        SafeRelease(ref factory);
        return best;
    }

    public static bool DeviceSupportsHevcVldMain(void* d3dDevice)
    {
        if (d3dDevice == null)
            return false;
        if (Failed(QueryInterface(d3dDevice, IID_ID3D11VideoDevice, out void* vdev)) || vdev == null)
            return false;

        bool supported = false;
        uint count = VideoDevice_GetVideoDecoderProfileCount(vdev);
        for (uint i = 0; i < count; i++)
        {
            if (Succeeded(VideoDevice_GetVideoDecoderProfile(vdev, i, out Guid profile)) &&
                profile == D3D11_DECODER_PROFILE_HEVC_VLD_MAIN)
            {
                supported = true;
                break;
            }
        }

        SafeRelease(ref vdev);
        return supported;
    }
}

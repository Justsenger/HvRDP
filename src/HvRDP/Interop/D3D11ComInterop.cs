using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace HvRDP.Graphics;

/// <summary>
/// Zero-reflection, NativeAOT-compatible unmanaged COM vtable wrappers and dynamic System32 loader
/// for Direct3D 11, DXGI 1.2, and Media Foundation hardware video decoding.
/// </summary>
internal static unsafe class D3D11ComInterop
{
    public const int S_OK = 0;
    public const int S_FALSE = 1;
    public const int E_FAIL = unchecked((int)0x80004005);
    public const int RPC_E_CHANGED_MODE = unchecked((int)0x80010106);
    public const int MF_E_TRANSFORM_NEED_MORE_INPUT = unchecked((int)0xC00D6D72);
    public const int MF_E_TRANSFORM_STREAM_CHANGE = unchecked((int)0xC00D6D61);

    public const uint D3D11_SDK_VERSION = 7;
    public const uint D3D11_CREATE_DEVICE_BGRA_SUPPORT = 0x20;
    public const uint D3D11_CREATE_DEVICE_VIDEO_SUPPORT = 0x800;

    public const int D3D_DRIVER_TYPE_UNKNOWN = 0;
    public const int D3D_DRIVER_TYPE_HARDWARE = 1;
    public const int D3D_DRIVER_TYPE_WARP = 5;

    public const uint D3D_FEATURE_LEVEL_10_0 = 0xa000;
    public const uint D3D_FEATURE_LEVEL_11_0 = 0xb000;
    public const uint D3D_FEATURE_LEVEL_11_1 = 0xb100;

    public const uint DXGI_FORMAT_R8G8_UNORM = 49;
    public const uint DXGI_FORMAT_R8_UNORM = 61;
    public const uint DXGI_FORMAT_B8G8R8A8_UNORM = 87;
    public const uint DXGI_FORMAT_NV12 = 103;

    public const uint DXGI_ADAPTER_FLAG_SOFTWARE = 2;

    public const uint D3D11_USAGE_DEFAULT = 0;
    public const uint D3D11_USAGE_STAGING = 3;

    public const uint D3D11_BIND_CONSTANT_BUFFER = 0x4;
    public const uint D3D11_BIND_SHADER_RESOURCE = 0x8;
    public const uint D3D11_BIND_RENDER_TARGET = 0x20;

    public const uint D3D11_CPU_ACCESS_READ = 0x20000;

    public const uint D3D11_RESOURCE_MISC_SHARED_KEYEDMUTEX = 0x100;
    public const uint D3D11_RESOURCE_MISC_SHARED_NTHANDLE = 0x800;

    public const uint D3D11_MAP_READ = 1;
    public const uint D3D11_SRV_DIMENSION_TEXTURE2D = 4;
    public const uint D3D11_PRIMITIVE_TOPOLOGY_TRIANGLESTRIP = 5;
    public const int D3D11_FILL_SOLID = 3;
    public const int D3D11_CULL_NONE = 1;

    public const uint GENERIC_ALL = 0x10000000;
    public const uint DUPLICATE_SAME_ACCESS = 0x00000002;
    public const uint COINIT_MULTITHREADED = 0x0;
    public const uint CLSCTX_INPROC_SERVER = 0x1;
    public const ushort VT_UI4 = 19;

    public const uint MF_VERSION = 0x00020070;
    public const uint MFSTARTUP_NOSOCKET = 0x1;
    public const uint MFVideoInterlace_Progressive = 2;

    public const uint MFT_ENUM_FLAG_SYNCMFT = 0x00000001;
    public const uint MFT_ENUM_FLAG_LOCALMFT = 0x00000002;
    public const uint MFT_ENUM_FLAG_SORTANDFILTER = 0x00000040;
    public const uint MFT_OUTPUT_STREAM_PROVIDES_SAMPLES = 0x00000100;

    public const int MFT_MESSAGE_SET_D3D_MANAGER = 0x00000002;
    public const int MFT_MESSAGE_NOTIFY_BEGIN_STREAMING = 0x10000000;
    public const int MFT_MESSAGE_NOTIFY_END_OF_STREAM = 0x10000002;
    public const int MFT_MESSAGE_NOTIFY_START_OF_STREAM = 0x10000003;

    public static readonly Guid IID_ID3D10Multithread = new(0x9b7e4e00, 0x342c, 0x4106, 0xa1, 0x9f, 0x4f, 0x27, 0x04, 0xf6, 0x89, 0xf0);
    public static readonly Guid IID_ID3D11Device1 = new(0xa04bfb29, 0x08ef, 0x43d6, 0xa4, 0x9c, 0xa9, 0xbd, 0xbd, 0xcb, 0xe6, 0x86);
    public static readonly Guid IID_ID3D11VideoDevice = new(0x10ec4d5b, 0x975a, 0x4689, 0xb9, 0xe4, 0xd0, 0xaa, 0xc3, 0x0f, 0xe3, 0x33);
    public static readonly Guid IID_ID3D11Texture2D = new(0x6f15aaf2, 0xd208, 0x4e89, 0x9a, 0xb4, 0x48, 0x95, 0x35, 0xd3, 0x4f, 0x9c);
    public static readonly Guid D3D11_DECODER_PROFILE_HEVC_VLD_MAIN = new(0x5b11d51b, 0x2f4c, 0x4452, 0xbc, 0xc3, 0x09, 0xf2, 0xa1, 0x16, 0x0c, 0xc0);
    public static readonly Guid IID_IDXGIDevice = new(0x54ec77fa, 0x1377, 0x44e6, 0x8c, 0x32, 0x88, 0xfd, 0x5f, 0x44, 0xc8, 0x4c);
    public static readonly Guid IID_IDXGIFactory1 = new(0x770aae78, 0xf26f, 0x4dba, 0xa8, 0x29, 0x25, 0x3c, 0x83, 0xd1, 0xb3, 0x87);
    public static readonly Guid IID_IDXGIResource1 = new(0x30961379, 0x4609, 0x4a41, 0x99, 0x8e, 0x54, 0xfe, 0x56, 0x7e, 0xe0, 0xc1);
    public static readonly Guid IID_IDXGIKeyedMutex = new(0x9d8e1289, 0xd7b3, 0x465f, 0x81, 0x26, 0x25, 0x0e, 0x34, 0x9a, 0xf8, 0x5d);
    public static readonly Guid IID_IMFDXGIBuffer = new(0xe7174cfa, 0x1c9e, 0x48b1, 0x88, 0x66, 0x62, 0x62, 0x26, 0xbf, 0xc2, 0x58);
    public static readonly Guid IID_IMFTransform = new(0xbf94c121, 0x5b05, 0x4e6f, 0x80, 0x00, 0xba, 0x59, 0x89, 0x61, 0x41, 0x4d);
    public static readonly Guid IID_ICodecAPI = new(0x901db4c7, 0x31ce, 0x41a2, 0x85, 0xdc, 0x8f, 0xa0, 0xbf, 0x41, 0xb8, 0xda);
    public static readonly Guid CLSID_CMSH264DecoderMFT = new(0x62CE7E72, 0x4C71, 0x4d20, 0xB1, 0x5D, 0x45, 0x28, 0x31, 0xA8, 0x7D, 0x9D);
    public static readonly Guid MFT_CATEGORY_VIDEO_DECODER = new(0xd6c02d4b, 0x6833, 0x45b4, 0x97, 0x1a, 0x05, 0xa4, 0xb0, 0x4b, 0xab, 0x91);
    public static readonly Guid MF_MT_MAJOR_TYPE = new(0x48eba18e, 0xf8c9, 0x4687, 0xbf, 0x11, 0x0a, 0x74, 0xc9, 0xf9, 0x6a, 0x8f);
    public static readonly Guid MF_MT_SUBTYPE = new(0xf7e34c9a, 0x42e8, 0x4714, 0xb7, 0x4b, 0xcb, 0x29, 0xd7, 0x2c, 0x35, 0xe5);
    public static readonly Guid MF_MT_FRAME_SIZE = new(0x1652c33d, 0xd6b2, 0x4012, 0xb8, 0x34, 0x72, 0x03, 0x08, 0x49, 0xa3, 0x7d);
    public static readonly Guid MF_MT_INTERLACE_MODE = new(0xe2724bb8, 0xe676, 0x4806, 0xb4, 0xb2, 0xa8, 0xd6, 0xef, 0xb4, 0x4c, 0xcd);
    public static readonly Guid MFMediaType_Video = new(0x73646976, 0x0000, 0x0010, 0x80, 0x00, 0x00, 0xAA, 0x00, 0x38, 0x9B, 0x71);
    public static readonly Guid MFVideoFormat_H264 = new(0x34363248, 0x0000, 0x0010, 0x80, 0x00, 0x00, 0xAA, 0x00, 0x38, 0x9B, 0x71);
    public static readonly Guid MFVideoFormat_HEVC = new(0x43564548, 0x0000, 0x0010, 0x80, 0x00, 0x00, 0xAA, 0x00, 0x38, 0x9B, 0x71);
    public static readonly Guid MFVideoFormat_NV12 = new(0x3231564E, 0x0000, 0x0010, 0x80, 0x00, 0x00, 0xAA, 0x00, 0x38, 0x9B, 0x71);
    public static readonly Guid CODECAPI_AVLowLatencyMode = new(0x9c27891a, 0xed7a, 0x40e1, 0x88, 0xe8, 0xb2, 0x27, 0x27, 0xa0, 0x24, 0xee);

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

    [StructLayout(LayoutKind.Sequential)]
    internal struct MFT_REGISTER_TYPE_INFO
    {
        public Guid guidMajorType;
        public Guid guidSubtype;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct MFT_OUTPUT_STREAM_INFO
    {
        public uint dwFlags;
        public uint cbSize;
        public uint cbAlignment;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct MFT_OUTPUT_DATA_BUFFER
    {
        public uint dwStreamID;
        public void* pSample;
        public uint dwStatus;
        public void* pEvents;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct ComVariant
    {
        public ushort vt;
        public ushort wReserved1;
        public ushort wReserved2;
        public ushort wReserved3;
        public nuint ulValOrPtr0;
        public nuint ptr1;
    }

    private static readonly object s_loadGate = new();
    private static bool s_attemptedLoad;
    private static bool s_d3dLoaded;
    private static bool s_mfLoaded;

    private static delegate* unmanaged[Stdcall]<void*, int, nint, uint, uint*, uint, uint, void**, uint*, void**, int> s_D3D11CreateDevice;
    private static delegate* unmanaged[Stdcall]<Guid*, void**, int> s_CreateDXGIFactory1;
    private static delegate* unmanaged[Stdcall]<uint, uint, int> s_MFStartup;
    private static delegate* unmanaged[Stdcall]<int> s_MFShutdown;
    private static delegate* unmanaged[Stdcall]<uint*, void**, int> s_MFCreateDXGIDeviceManager;
    private static delegate* unmanaged[Stdcall]<void**, int> s_MFCreateSample;
    private static delegate* unmanaged[Stdcall]<uint, void**, int> s_MFCreateMemoryBuffer;
    private static delegate* unmanaged[Stdcall]<void**, int> s_MFCreateMediaType;
    private static delegate* unmanaged[Stdcall]<Guid, uint, MFT_REGISTER_TYPE_INFO*, MFT_REGISTER_TYPE_INFO*, void***, uint*, int> s_MFTEnumEx;
    private static delegate* unmanaged[Stdcall]<void*, uint, int> s_CoInitializeEx;
    private static delegate* unmanaged[Stdcall]<void> s_CoUninitialize;
    private static delegate* unmanaged[Stdcall]<Guid*, void*, uint, Guid*, void**, int> s_CoCreateInstance;
    private static delegate* unmanaged[Stdcall]<void*, void> s_CoTaskMemFree;

    public static bool EnsureLoaded()
    {
        if (Volatile.Read(ref s_attemptedLoad))
            return s_d3dLoaded;

        lock (s_loadGate)
        {
            if (s_attemptedLoad)
                return s_d3dLoaded;

            if (NativeLibrary.TryLoad("d3d11.dll", typeof(D3D11ComInterop).Assembly, DllImportSearchPath.System32, out nint d3d) &&
                NativeLibrary.TryGetExport(d3d, "D3D11CreateDevice", out nint pCreateDev))
            {
                s_D3D11CreateDevice = (delegate* unmanaged[Stdcall]<void*, int, nint, uint, uint*, uint, uint, void**, uint*, void**, int>)pCreateDev;
                s_d3dLoaded = true;
            }

            if (NativeLibrary.TryLoad("dxgi.dll", typeof(D3D11ComInterop).Assembly, DllImportSearchPath.System32, out nint dxgi) &&
                NativeLibrary.TryGetExport(dxgi, "CreateDXGIFactory1", out nint pFactory1))
            {
                s_CreateDXGIFactory1 = (delegate* unmanaged[Stdcall]<Guid*, void**, int>)pFactory1;
            }

            if (NativeLibrary.TryLoad("ole32.dll", typeof(D3D11ComInterop).Assembly, DllImportSearchPath.System32, out nint ole32))
            {
                if (NativeLibrary.TryGetExport(ole32, "CoInitializeEx", out nint pCoInit))
                    s_CoInitializeEx = (delegate* unmanaged[Stdcall]<void*, uint, int>)pCoInit;
                if (NativeLibrary.TryGetExport(ole32, "CoUninitialize", out nint pCoUninit))
                    s_CoUninitialize = (delegate* unmanaged[Stdcall]<void>)pCoUninit;
                if (NativeLibrary.TryGetExport(ole32, "CoCreateInstance", out nint pCoCreate))
                    s_CoCreateInstance = (delegate* unmanaged[Stdcall]<Guid*, void*, uint, Guid*, void**, int>)pCoCreate;
                if (NativeLibrary.TryGetExport(ole32, "CoTaskMemFree", out nint pCoFree))
                    s_CoTaskMemFree = (delegate* unmanaged[Stdcall]<void*, void>)pCoFree;
            }

            if (NativeLibrary.TryLoad("mfplat.dll", typeof(D3D11ComInterop).Assembly, DllImportSearchPath.System32, out nint mfplat))
            {
                if (NativeLibrary.TryGetExport(mfplat, "MFStartup", out nint pStartup))
                    s_MFStartup = (delegate* unmanaged[Stdcall]<uint, uint, int>)pStartup;
                if (NativeLibrary.TryGetExport(mfplat, "MFShutdown", out nint pShutdown))
                    s_MFShutdown = (delegate* unmanaged[Stdcall]<int>)pShutdown;
                if (NativeLibrary.TryGetExport(mfplat, "MFCreateDXGIDeviceManager", out nint pDxgiMgr))
                    s_MFCreateDXGIDeviceManager = (delegate* unmanaged[Stdcall]<uint*, void**, int>)pDxgiMgr;
                if (NativeLibrary.TryGetExport(mfplat, "MFCreateSample", out nint pSample))
                    s_MFCreateSample = (delegate* unmanaged[Stdcall]<void**, int>)pSample;
                if (NativeLibrary.TryGetExport(mfplat, "MFCreateMemoryBuffer", out nint pMemBuf))
                    s_MFCreateMemoryBuffer = (delegate* unmanaged[Stdcall]<uint, void**, int>)pMemBuf;
                if (NativeLibrary.TryGetExport(mfplat, "MFCreateMediaType", out nint pMediaType))
                    s_MFCreateMediaType = (delegate* unmanaged[Stdcall]<void**, int>)pMediaType;
                if (NativeLibrary.TryGetExport(mfplat, "MFTEnumEx", out nint pEnumEx))
                    s_MFTEnumEx = (delegate* unmanaged[Stdcall]<Guid, uint, MFT_REGISTER_TYPE_INFO*, MFT_REGISTER_TYPE_INFO*, void***, uint*, int>)pEnumEx;

                s_mfLoaded = s_MFStartup != null &&
                             s_MFShutdown != null &&
                             s_MFCreateDXGIDeviceManager != null &&
                             s_MFCreateSample != null &&
                             s_MFCreateMemoryBuffer != null &&
                             s_MFCreateMediaType != null &&
                             s_CoCreateInstance != null;
            }

            Volatile.Write(ref s_attemptedLoad, true);
            return s_d3dLoaded;
        }
    }

    public static bool IsMediaFoundationLoaded
    {
        get
        {
            _ = EnsureLoaded();
            return s_mfLoaded;
        }
    }

    public static bool HasMftEnumEx
    {
        get
        {
            _ = EnsureLoaded();
            return s_mfLoaded && s_MFTEnumEx != null && s_CoTaskMemFree != null;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool Succeeded(int hr) => hr >= 0;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool Failed(int hr) => hr < 0;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void** Vtbl(void* comObj) => *(void***)comObj;

    public static int QueryInterface(void* comObj, in Guid iid, out void* ppv)
    {
        ppv = null;
        if (comObj == null)
            return E_FAIL;
        Guid local = iid;
        void* outPtr = null;
        int hr = ((delegate* unmanaged[Stdcall]<void*, Guid*, void**, int>)Vtbl(comObj)[0])(comObj, &local, &outPtr);
        ppv = outPtr;
        return hr;
    }

    public static uint SafeRelease(ref void* comObj)
    {
        void* p = comObj;
        comObj = null;
        return p == null ? 0 : ((delegate* unmanaged[Stdcall]<void*, uint>)Vtbl(p)[2])(p);
    }

    public static void ReleaseRaw(void* comObj)
    {
        if (comObj != null)
            _ = ((delegate* unmanaged[Stdcall]<void*, uint>)Vtbl(comObj)[2])(comObj);
    }

    // ---- Dynamic DLL entrypoints ----

    public static int D3D11CreateDevice(
        void* adapter,
        int driverType,
        uint flags,
        ReadOnlySpan<uint> featureLevels,
        out void* device,
        out uint selectedLevel,
        out void* immediateContext)
    {
        device = null;
        selectedLevel = 0;
        immediateContext = null;
        if (!EnsureLoaded() || s_D3D11CreateDevice == null)
            return E_FAIL;

        void* dev = null;
        void* ctx = null;
        uint fl = 0;
        fixed (uint* pLevels = featureLevels)
        {
            int hr = s_D3D11CreateDevice(
                adapter,
                driverType,
                0,
                flags,
                pLevels,
                (uint)featureLevels.Length,
                D3D11_SDK_VERSION,
                &dev,
                &fl,
                &ctx);
            device = dev;
            selectedLevel = fl;
            immediateContext = ctx;
            return hr;
        }
    }

    public static int CreateDXGIFactory1(out void* factory)
    {
        factory = null;
        if (!EnsureLoaded() || s_CreateDXGIFactory1 == null)
            return E_FAIL;
        Guid iid = IID_IDXGIFactory1;
        void* p = null;
        int hr = s_CreateDXGIFactory1(&iid, &p);
        factory = p;
        return hr;
    }

    public static int MFStartup() => s_MFStartup != null ? s_MFStartup(MF_VERSION, MFSTARTUP_NOSOCKET) : E_FAIL;
    public static int MFShutdown() => s_MFShutdown != null ? s_MFShutdown() : E_FAIL;

    public static int MFCreateDXGIDeviceManager(out uint resetToken, out void* manager)
    {
        resetToken = 0;
        manager = null;
        if (s_MFCreateDXGIDeviceManager == null)
            return E_FAIL;
        uint tok = 0;
        void* mgr = null;
        int hr = s_MFCreateDXGIDeviceManager(&tok, &mgr);
        resetToken = tok;
        manager = mgr;
        return hr;
    }

    public static int MFCreateSample(out void* sample)
    {
        sample = null;
        if (s_MFCreateSample == null)
            return E_FAIL;
        void* p = null;
        int hr = s_MFCreateSample(&p);
        sample = p;
        return hr;
    }

    public static int MFCreateMemoryBuffer(uint maxLength, out void* buffer)
    {
        buffer = null;
        if (s_MFCreateMemoryBuffer == null)
            return E_FAIL;
        void* p = null;
        int hr = s_MFCreateMemoryBuffer(maxLength, &p);
        buffer = p;
        return hr;
    }

    public static int MFCreateMediaType(out void* mediaType)
    {
        mediaType = null;
        if (s_MFCreateMediaType == null)
            return E_FAIL;
        void* p = null;
        int hr = s_MFCreateMediaType(&p);
        mediaType = p;
        return hr;
    }

    public static int MFTEnumEx(
        Guid category,
        uint flags,
        in MFT_REGISTER_TYPE_INFO inputType,
        in MFT_REGISTER_TYPE_INFO outputType,
        out void** activates,
        out uint count)
    {
        activates = null;
        count = 0;
        if (s_MFTEnumEx == null)
            return E_FAIL;
        MFT_REGISTER_TYPE_INFO inLocal = inputType;
        MFT_REGISTER_TYPE_INFO outLocal = outputType;
        void** ppAct = null;
        uint cnt = 0;
        int hr = s_MFTEnumEx(category, flags, &inLocal, &outLocal, &ppAct, &cnt);
        activates = ppAct;
        count = cnt;
        return hr;
    }

    public static int CoInitializeEx(uint dwCoInit) => s_CoInitializeEx != null ? s_CoInitializeEx(null, dwCoInit) : E_FAIL;
    public static void CoUninitialize() { if (s_CoUninitialize != null) s_CoUninitialize(); }

    public static int CoCreateInstance(in Guid clsid, uint clsCtx, in Guid iid, out void* ppv)
    {
        ppv = null;
        if (s_CoCreateInstance == null)
            return E_FAIL;
        Guid c = clsid;
        Guid i = iid;
        void* p = null;
        int hr = s_CoCreateInstance(&c, null, clsCtx, &i, &p);
        ppv = p;
        return hr;
    }

    public static void CoTaskMemFree(void* mem)
    {
        if (mem != null && s_CoTaskMemFree != null)
            s_CoTaskMemFree(mem);
    }

    // ---- ID3D10Multithread ----

    public static void Multithread_SetProtected(void* mt, bool enabled)
        => _ = ((delegate* unmanaged[Stdcall]<void*, int, int>)Vtbl(mt)[5])(mt, enabled ? 1 : 0);

    // ---- ID3D11Device / ID3D11Device1 ----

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

    public static void Texture2D_GetDesc(void* tex, out D3D11_TEXTURE2D_DESC desc)
    {
        D3D11_TEXTURE2D_DESC d = default;
        ((delegate* unmanaged[Stdcall]<void*, D3D11_TEXTURE2D_DESC*, void>)Vtbl(tex)[10])(tex, &d);
        desc = d;
    }

    // ---- ID3D11VideoDevice ----

    public static uint VideoDevice_GetVideoDecoderProfileCount(void* vdev)
        => ((delegate* unmanaged[Stdcall]<void*, uint>)Vtbl(vdev)[11])(vdev);

    public static int VideoDevice_GetVideoDecoderProfile(void* vdev, uint index, out Guid profile)
    {
        Guid g = default;
        int hr = ((delegate* unmanaged[Stdcall]<void*, uint, Guid*, int>)Vtbl(vdev)[12])(vdev, index, &g);
        profile = g;
        return hr;
    }

    // ---- ID3D11DeviceContext ----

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

    // ---- DXGI ----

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

    // ---- Media Foundation COM methods ----

    public static int DxgiManager_ResetDevice(void* mgr, void* d3dDevice, uint resetToken)
        => ((delegate* unmanaged[Stdcall]<void*, void*, uint, int>)Vtbl(mgr)[7])(mgr, d3dDevice, resetToken);

    public static int Attributes_GetUINT64(void* attr, in Guid key, out ulong value)
    {
        Guid k = key;
        ulong v = 0;
        int hr = ((delegate* unmanaged[Stdcall]<void*, Guid*, ulong*, int>)Vtbl(attr)[8])(attr, &k, &v);
        value = v;
        return hr;
    }

    public static int Attributes_GetGUID(void* attr, in Guid key, out Guid value)
    {
        Guid k = key;
        Guid v = default;
        int hr = ((delegate* unmanaged[Stdcall]<void*, Guid*, Guid*, int>)Vtbl(attr)[10])(attr, &k, &v);
        value = v;
        return hr;
    }

    public static int Attributes_SetUINT32(void* attr, in Guid key, uint value)
    {
        Guid k = key;
        return ((delegate* unmanaged[Stdcall]<void*, Guid*, uint, int>)Vtbl(attr)[21])(attr, &k, value);
    }

    public static int Attributes_SetUINT64(void* attr, in Guid key, ulong value)
    {
        Guid k = key;
        return ((delegate* unmanaged[Stdcall]<void*, Guid*, ulong, int>)Vtbl(attr)[22])(attr, &k, value);
    }

    public static int Attributes_SetGUID(void* attr, in Guid key, in Guid value)
    {
        Guid k = key;
        Guid v = value;
        return ((delegate* unmanaged[Stdcall]<void*, Guid*, Guid*, int>)Vtbl(attr)[24])(attr, &k, &v);
    }

    public static int MediaBuffer_Lock(void* buf, out byte* ptr)
    {
        byte* p = null;
        int hr = ((delegate* unmanaged[Stdcall]<void*, byte**, uint*, uint*, int>)Vtbl(buf)[3])(buf, &p, null, null);
        ptr = p;
        return hr;
    }

    public static int MediaBuffer_Unlock(void* buf)
        => ((delegate* unmanaged[Stdcall]<void*, int>)Vtbl(buf)[4])(buf);

    public static int MediaBuffer_SetCurrentLength(void* buf, uint length)
        => ((delegate* unmanaged[Stdcall]<void*, uint, int>)Vtbl(buf)[6])(buf, length);

    public static int DxgiBuffer_GetResource(void* dxgiBuf, in Guid iid, out void* resource)
    {
        Guid local = iid;
        void* p = null;
        int hr = ((delegate* unmanaged[Stdcall]<void*, Guid*, void**, int>)Vtbl(dxgiBuf)[3])(dxgiBuf, &local, &p);
        resource = p;
        return hr;
    }

    public static int DxgiBuffer_GetSubresourceIndex(void* dxgiBuf, out uint subresource)
    {
        uint idx = 0;
        int hr = ((delegate* unmanaged[Stdcall]<void*, uint*, int>)Vtbl(dxgiBuf)[4])(dxgiBuf, &idx);
        subresource = idx;
        return hr;
    }

    public static int Sample_SetSampleTime(void* sample, long hnsTime)
        => ((delegate* unmanaged[Stdcall]<void*, long, int>)Vtbl(sample)[36])(sample, hnsTime);

    public static int Sample_SetSampleDuration(void* sample, long hnsDuration)
        => ((delegate* unmanaged[Stdcall]<void*, long, int>)Vtbl(sample)[38])(sample, hnsDuration);

    public static int Sample_GetBufferByIndex(void* sample, uint index, out void* buffer)
    {
        void* p = null;
        int hr = ((delegate* unmanaged[Stdcall]<void*, uint, void**, int>)Vtbl(sample)[40])(sample, index, &p);
        buffer = p;
        return hr;
    }

    public static int Sample_AddBuffer(void* sample, void* buffer)
        => ((delegate* unmanaged[Stdcall]<void*, void*, int>)Vtbl(sample)[42])(sample, buffer);

    public static int Activate_ActivateObject(void* activate, in Guid iid, out void* obj)
    {
        Guid local = iid;
        void* p = null;
        int hr = ((delegate* unmanaged[Stdcall]<void*, Guid*, void**, int>)Vtbl(activate)[33])(activate, &local, &p);
        obj = p;
        return hr;
    }

    public static int Transform_GetOutputStreamInfo(void* mft, uint streamId, out MFT_OUTPUT_STREAM_INFO info)
    {
        MFT_OUTPUT_STREAM_INFO osi = default;
        int hr = ((delegate* unmanaged[Stdcall]<void*, uint, MFT_OUTPUT_STREAM_INFO*, int>)Vtbl(mft)[7])(mft, streamId, &osi);
        info = osi;
        return hr;
    }

    public static int Transform_GetAttributes(void* mft, out void* attributes)
    {
        void* p = null;
        int hr = ((delegate* unmanaged[Stdcall]<void*, void**, int>)Vtbl(mft)[8])(mft, &p);
        attributes = p;
        return hr;
    }

    public static int Transform_GetOutputAvailableType(void* mft, uint streamId, uint typeIndex, out void* mediaType)
    {
        void* p = null;
        int hr = ((delegate* unmanaged[Stdcall]<void*, uint, uint, void**, int>)Vtbl(mft)[14])(mft, streamId, typeIndex, &p);
        mediaType = p;
        return hr;
    }

    public static int Transform_SetInputType(void* mft, uint streamId, void* mediaType, uint flags)
        => ((delegate* unmanaged[Stdcall]<void*, uint, void*, uint, int>)Vtbl(mft)[15])(mft, streamId, mediaType, flags);

    public static int Transform_SetOutputType(void* mft, uint streamId, void* mediaType, uint flags)
        => ((delegate* unmanaged[Stdcall]<void*, uint, void*, uint, int>)Vtbl(mft)[16])(mft, streamId, mediaType, flags);

    public static int Transform_ProcessMessage(void* mft, int message, nuint param)
        => ((delegate* unmanaged[Stdcall]<void*, int, nuint, int>)Vtbl(mft)[23])(mft, message, param);

    public static int Transform_ProcessInput(void* mft, uint streamId, void* sample, uint flags)
        => ((delegate* unmanaged[Stdcall]<void*, uint, void*, uint, int>)Vtbl(mft)[24])(mft, streamId, sample, flags);

    public static int Transform_ProcessOutput(void* mft, uint flags, uint bufferCount, MFT_OUTPUT_DATA_BUFFER* outputBuffers, out uint status)
    {
        uint st = 0;
        int hr = ((delegate* unmanaged[Stdcall]<void*, uint, uint, MFT_OUTPUT_DATA_BUFFER*, uint*, int>)Vtbl(mft)[25])(mft, flags, bufferCount, outputBuffers, &st);
        status = st;
        return hr;
    }

    public static int CodecApi_SetUint32(void* codecApi, in Guid api, uint value)
    {
        Guid k = api;
        ComVariant v = new()
        {
            vt = VT_UI4,
            ulValOrPtr0 = value,
        };
        return ((delegate* unmanaged[Stdcall]<void*, Guid*, ComVariant*, int>)Vtbl(codecApi)[9])(codecApi, &k, &v);
    }

    // ---- Hardware adapter selection & profile queries ----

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

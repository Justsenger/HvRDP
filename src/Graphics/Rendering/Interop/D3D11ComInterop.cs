using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace HvRDP.Graphics;

/// <summary>
/// Zero-reflection, NativeAOT-compatible unmanaged COM vtable wrappers and dynamic System32 loader
/// for Direct3D 11, DXGI 1.2, and Media Foundation hardware video decoding.
/// </summary>
internal static unsafe partial class D3D11ComInterop
{
    public const int S_OK = 0;
    public const int S_FALSE = 1;
    public const int E_FAIL = unchecked((int)0x80004005);
    public const int RPC_E_CHANGED_MODE = unchecked((int)0x80010106);
    public const int MF_E_TRANSFORM_NEED_MORE_INPUT = unchecked((int)0xC00D6D72);
    public const int MF_E_TRANSFORM_STREAM_CHANGE = unchecked((int)0xC00D6D61);
    public const int MF_E_NOTACCEPTING = unchecked((int)0xC00D36B5);
    public const int MF_E_NO_MORE_TYPES = unchecked((int)0xC00D36B9);
    public const int MF_E_ATTRIBUTENOTFOUND = unchecked((int)0xC00D36E6);
    public const int MF_E_DXGI_DEVICE_NOT_INITIALIZED = unchecked((int)0x80041000);
    public const int MF_E_DXGI_NEW_VIDEO_DEVICE = unchecked((int)0x80041001);
    public const int DXGI_ERROR_NOT_FOUND = unchecked((int)0x887A0002);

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
    public const uint MFT_ENUM_FLAG_ASYNCMFT = 0x00000002;
    public const uint MFT_ENUM_FLAG_HARDWARE = 0x00000004;
    public const uint MFT_ENUM_FLAG_FIELDOFUSE = 0x00000008;
    public const uint MFT_ENUM_FLAG_LOCALMFT = 0x00000010;
    public const uint MFT_ENUM_FLAG_SORTANDFILTER = 0x00000040;
    public const uint MFT_OUTPUT_STREAM_PROVIDES_SAMPLES = 0x00000100;

    public const int MFT_MESSAGE_SET_D3D_MANAGER = 0x00000002;
    public const int MFT_MESSAGE_NOTIFY_BEGIN_STREAMING = 0x10000000;
    public const int MFT_MESSAGE_NOTIFY_END_OF_STREAM = 0x10000002;
    public const int MFT_MESSAGE_NOTIFY_START_OF_STREAM = 0x10000003;

    public static readonly Guid IID_ID3D10Multithread = new(0x9b7e4e00, 0x342c, 0x4106, 0xa1, 0x9f, 0x4f, 0x27, 0x04, 0xf6, 0x89, 0xf0);
    public static readonly Guid IID_ID3D11Device1 = new(0xa04bfb29, 0x08ef, 0x43d6, 0xa4, 0x9c, 0xa9, 0xbd, 0xbd, 0xcb, 0xe6, 0x86);
    public static readonly Guid IID_ID3D11DeviceChild = new(0x1841e5c8, 0x16b0, 0x489b, 0xbc, 0xc8, 0x44, 0xcf, 0xb0, 0xd5, 0xde, 0xae);
    public static readonly Guid IID_ID3D11VideoDevice = new(0x10ec4d5b, 0x975a, 0x4689, 0xb9, 0xe4, 0xd0, 0xaa, 0xc3, 0x0f, 0xe3, 0x33);
    public static readonly Guid IID_ID3D11VideoDevice1 = new(0x29da1d51, 0x1321, 0x4454, 0x80, 0x4b, 0xf5, 0xfc, 0x9f, 0x86, 0x1f, 0x0f);
    public static readonly Guid IID_ID3D11Texture2D = new(0x6f15aaf2, 0xd208, 0x4e89, 0x9a, 0xb4, 0x48, 0x95, 0x35, 0xd3, 0x4f, 0x9c);
    public static readonly Guid D3D11_DECODER_PROFILE_H264_VLD_NOFGT = new(0x1b81be68, 0xa0c7, 0x11d3, 0xb9, 0x84, 0x00, 0xc0, 0x4f, 0x2e, 0x73, 0xc5);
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
    public static readonly Guid MF_MT_MINIMUM_DISPLAY_APERTURE = new(0xd7388766, 0x18fe, 0x48c6, 0xa1, 0x77, 0xee, 0x89, 0x48, 0x67, 0xc8, 0xc4);
    public static readonly Guid MF_MT_YUV_MATRIX = new(0x3e23d450, 0x2c75, 0x4d25, 0xa0, 0x0e, 0xb9, 0x16, 0x70, 0xd1, 0x23, 0x27);
    public static readonly Guid MF_MT_VIDEO_NOMINAL_RANGE = new(0xc21b8ee5, 0xb956, 0x4071, 0x8d, 0xaf, 0x32, 0x5e, 0xdf, 0x5c, 0xab, 0x11);
    public static readonly Guid MF_TRANSFORM_ASYNC = new(0xf81a699a, 0x649a, 0x497d, 0x8c, 0x73, 0x29, 0xf8, 0xfe, 0xd6, 0xad, 0x7a);
    public static readonly Guid MF_NALU_LENGTH_SET = new(0xa7911d53, 0x12a4, 0x4965, 0xae, 0x70, 0x6e, 0xad, 0xd6, 0xff, 0x05, 0x51);
    public static readonly Guid MF_NALU_LENGTH_INFORMATION = new(0x19124e7c, 0xad4b, 0x465f, 0xbb, 0x18, 0x20, 0x18, 0x62, 0x87, 0xb6, 0xaf);
    public static readonly Guid MFMediaType_Video = new(0x73646976, 0x0000, 0x0010, 0x80, 0x00, 0x00, 0xAA, 0x00, 0x38, 0x9B, 0x71);
    public static readonly Guid MFVideoFormat_H264 = new(0x34363248, 0x0000, 0x0010, 0x80, 0x00, 0x00, 0xAA, 0x00, 0x38, 0x9B, 0x71);
    public static readonly Guid MFVideoFormat_HEVC = new(0x43564548, 0x0000, 0x0010, 0x80, 0x00, 0x00, 0xAA, 0x00, 0x38, 0x9B, 0x71);
    public static readonly Guid MFVideoFormat_NV12 = new(0x3231564E, 0x0000, 0x0010, 0x80, 0x00, 0x00, 0xAA, 0x00, 0x38, 0x9B, 0x71);
    public static readonly Guid CODECAPI_AVLowLatencyMode = new(0x9c27891a, 0xed7a, 0x40e1, 0x88, 0xe8, 0xb2, 0x27, 0x27, 0xa0, 0x24, 0xee);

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

    // Dynamic DLL entrypoints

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
}

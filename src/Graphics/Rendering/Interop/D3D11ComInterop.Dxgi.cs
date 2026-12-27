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

    internal static bool Factory1_IsCurrent(void* factory)
        => ((delegate* unmanaged[Stdcall]<void*, int>)Vtbl(factory)[13])(factory) != 0;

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

    // The raw adapter type (15) identifies IDD proxies even when DXGI reports
    // the backing GPU's name, PCI IDs and memory. The render adapter type (57) does not.
    private const uint KMTQAITYPE_ADAPTERTYPE = 15;

    [StructLayout(LayoutKind.Sequential)]
    internal struct D3DKMT_OPENADAPTERFROMLUID
    {
        public Luid AdapterLuid;
        public uint hAdapter;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct D3DKMT_QUERYADAPTERINFO
    {
        public uint hAdapter;
        public uint Type;
        public void* pPrivateDriverData;
        public uint PrivateDriverDataSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct D3DKMT_CLOSEADAPTER
    {
        public uint hAdapter;
    }

    internal static uint? QueryAdapterType(Luid luid)
    {
        if (!NativeLibrary.TryLoad("gdi32.dll", typeof(D3D11ComInterop).Assembly, DllImportSearchPath.System32, out nint gdi))
            return null;
        try
        {
            if (!NativeLibrary.TryGetExport(gdi, "D3DKMTOpenAdapterFromLuid", out nint open) ||
                !NativeLibrary.TryGetExport(gdi, "D3DKMTQueryAdapterInfo", out nint query) ||
                !NativeLibrary.TryGetExport(gdi, "D3DKMTCloseAdapter", out nint close))
                return null;

            D3DKMT_OPENADAPTERFROMLUID request = new() { AdapterLuid = luid };
            if (((delegate* unmanaged[Stdcall]<D3DKMT_OPENADAPTERFROMLUID*, int>)open)(&request) < 0)
                return null;

            try
            {
                uint value = 0;
                D3DKMT_QUERYADAPTERINFO info = new()
                {
                    hAdapter = request.hAdapter,
                    Type = KMTQAITYPE_ADAPTERTYPE,
                    pPrivateDriverData = &value,
                    PrivateDriverDataSize = sizeof(uint)
                };
                int status = ((delegate* unmanaged[Stdcall]<D3DKMT_QUERYADAPTERINFO*, int>)query)(&info);
                return status >= 0 ? value : null;
            }
            finally
            {
                D3DKMT_CLOSEADAPTER release = new() { hAdapter = request.hAdapter };
                _ = ((delegate* unmanaged[Stdcall]<D3DKMT_CLOSEADAPTER*, int>)close)(&release);
            }
        }
        finally { NativeLibrary.Free(gdi); }
    }

    internal enum OutputRole { Unknown, Headless, Secondary, Primary }

    internal readonly record struct AdapterCandidate(long Luid, uint Flags, uint? AdapterType, OutputRole Output);

    internal static OutputRole ClassifyOutput(in DXGI_OUTPUT_DESC output)
    {
        Win32Rect r = output.DesktopCoordinates;
        if (output.AttachedToDesktop == 0 || r.Left >= r.Right || r.Top >= r.Bottom)
            return OutputRole.Headless;
        return r.Left <= 0 && r.Right > 0 && r.Top <= 0 && r.Bottom > 0 ? OutputRole.Primary : OutputRole.Secondary;
    }

    internal static OutputRole GetOutputRole(void* adapter)
    {
        OutputRole best = OutputRole.Headless;
        bool incomplete = false;
        for (uint i = 0; ; i++)
        {
            int hr = Adapter_EnumOutputs(adapter, i, out void* output);
            try
            {
                if (hr == DXGI_ERROR_NOT_FOUND)
                    break;
                if (Failed(hr) || output == null)
                {
                    incomplete = true;
                    break;
                }
                if (Failed(Output_GetDesc(output, out var desc)))
                {
                    incomplete = true;
                    continue;
                }
                OutputRole role = ClassifyOutput(desc);
                if (role > best) best = role;
                if (best == OutputRole.Primary) break;
            }
            finally { SafeRelease(ref output); }
        }
        return incomplete && best == OutputRole.Headless ? OutputRole.Unknown : best;
    }

    private static bool IsHardwareCandidate(AdapterCandidate candidate)
    {
        const uint remote = 1;
        const uint render = 1, software = 4, indirect = 0x40, computeOnly = 0x800;
        if ((candidate.Flags & (remote | DXGI_ADAPTER_FLAG_SOFTWARE)) != 0)
            return false;
        return candidate.AdapterType is not uint type ||
            ((type & render) != 0 && (type & (software | indirect | computeOnly)) == 0);
    }

    // Keep DXGI order for ties. Filter before deduplication so a proxy cannot hide a usable entry.
    internal static int[] RankHardwareAdapters(IReadOnlyList<AdapterCandidate> adapters, long preferredLuid = 0) =>
        Enumerable.Range(0, adapters.Count)
            .Where(i => IsHardwareCandidate(adapters[i]))
            .OrderByDescending(i => preferredLuid != 0 && adapters[i].Luid == preferredLuid)
            .ThenByDescending(i => adapters[i].AdapterType.HasValue)
            .ThenByDescending(i => adapters[i].Output)
            .DistinctBy(i => adapters[i].Luid)
            .ToArray();

    /// <summary>
    /// Each returned IDXGIAdapter1 owns one reference. Release every entry after both device passes,
    /// including untried entries on early success. No display is required for video decoding.
    /// </summary>
    internal static nint[] EnumerateHardwareAdapterCandidates(long preferredLuid = 0)
    {
        for (int attempt = 0; attempt < 2; attempt++)
        {
            var owned = new List<nint>();
            var candidates = new List<AdapterCandidate>();
            void* factory = null;
            try
            {
                if (Failed(CreateDXGIFactory1(out factory)) || factory == null)
                    return [];

                for (uint i = 0; ; i++)
                {
                    int hr = Factory1_EnumAdapters1(factory, i, out void* adapter);
                    try
                    {
                        if (Failed(hr) || adapter == null)
                            break;
                        if (Failed(Adapter1_GetDesc1(adapter, out var desc)))
                            continue;

                        candidates.Add(new(desc.AdapterLuid.ToInt64(), desc.Flags,
                            QueryAdapterType(desc.AdapterLuid), GetOutputRole(adapter)));
                        owned.Add((nint)adapter);
                        adapter = null;
                    }
                    finally { SafeRelease(ref adapter); }
                }

                if (!Factory1_IsCurrent(factory))
                    continue;

                int[] order = RankHardwareAdapters(candidates, preferredLuid);
                var result = new nint[order.Length];
                for (int i = 0; i < order.Length; i++)
                {
                    result[i] = owned[order[i]];
                    owned[order[i]] = 0;
                }
                return result;
            }
            finally
            {
                foreach (nint adapter in owned) ReleaseRaw((void*)adapter);
                SafeRelease(ref factory);
            }
        }
        return [];
    }

    public static void* PickDisplayHardwareAdapter()
    {
        nint[] adapters = EnumerateHardwareAdapterCandidates();
        for (int i = 1; i < adapters.Length; i++)
            ReleaseRaw((void*)adapters[i]);
        return adapters.Length == 0 ? null : (void*)adapters[0];
    }

    // A preflight point for callers that do not yet know the encoded size.
    public static bool DeviceSupportsHevcVldMain(void* d3dDevice) =>
        CheckDecoderSupport(d3dDevice, D3D11_DECODER_PROFILE_HEVC_VLD_MAIN, 1920, 1080, out _, out _);

    internal static bool SupportsRealtimeDecode(uint caps)
    {
        const uint nonRealTime = 0x2, downsampleRequired = 0x8, unsupported = 0x10;
        return (caps & (nonRealTime | downsampleRequired | unsupported)) == 0;
    }

    /// <summary>
    /// Checks full-size NV12 at the supplied coded dimensions, 60 fps and 20 Mbit/s.
    /// A positive count alone does not imply real-time support. Missing caps fail this preflight.
    /// The caller retains the device and must still validate the actual decoder and stream.
    /// </summary>
    internal static bool CheckDecoderSupport(void* d3dDevice, in Guid profile, uint width, uint height,
        out int configCount, out uint decoderCaps)
    {
        configCount = 0;
        decoderCaps = 0;
        if (d3dDevice == null || profile == Guid.Empty || width == 0 || height == 0 ||
            (Device_GetCreationFlags(d3dDevice) & D3D11_CREATE_DEVICE_VIDEO_SUPPORT) == 0)
            return false;

        void* video = null;
        void* video1 = null;
        try
        {
            if (Failed(QueryInterface(d3dDevice, IID_ID3D11VideoDevice, out video)) || video == null ||
                !HasDecoderProfile(video, profile) ||
                Failed(VideoDevice_CheckVideoDecoderFormat(video, profile, DXGI_FORMAT_NV12, out bool supported)) || !supported)
                return false;

            D3D11_VIDEO_DECODER_DESC desc = new()
            {
                Guid = profile, SampleWidth = width, SampleHeight = height, OutputFormat = DXGI_FORMAT_NV12
            };
            if (Failed(VideoDevice_GetVideoDecoderConfigCount(video, desc, out uint count)) || count is 0 or > int.MaxValue)
                return false;
            configCount = (int)count;
            if (!HasReadableConfig(video, desc, count))
                return false;

            const int E_NOINTERFACE = unchecked((int)0x80004002);
            int v1Hr = QueryInterface(d3dDevice, IID_ID3D11VideoDevice1, out video1);
            if (v1Hr == E_NOINTERFACE)
                return width <= 4096 && height <= 2304;
            if (Failed(v1Hr) || video1 == null)
                return false;

            DXGI_RATIONAL rate = new() { Numerator = 60, Denominator = 1 };
            return Succeeded(VideoDevice1_GetVideoDecoderCaps(video1, profile, width, height, rate,
                20_000_000, null, out decoderCaps)) && SupportsRealtimeDecode(decoderCaps);
        }
        finally
        {
            SafeRelease(ref video1);
            SafeRelease(ref video);
        }
    }

    // Bound the work per driver-supplied list, including a list of failing entries.
    private const uint MaxProbeEntries = 4096;

    private static bool HasDecoderProfile(void* video, in Guid profile)
    {
        uint count = Math.Min(VideoDevice_GetVideoDecoderProfileCount(video), MaxProbeEntries);
        for (uint i = 0; i < count; i++)
            if (Succeeded(VideoDevice_GetVideoDecoderProfile(video, i, out var candidate)) && candidate == profile)
                return true;
        return false;
    }

    private static bool HasReadableConfig(void* video, in D3D11_VIDEO_DECODER_DESC desc, uint count)
    {
        for (uint i = 0; i < Math.Min(count, MaxProbeEntries); i++)
            if (Succeeded(VideoDevice_GetVideoDecoderConfig(video, desc, i, out _)))
                return true;
        return false;
    }
}

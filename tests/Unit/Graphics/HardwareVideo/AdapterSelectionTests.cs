using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using static HvRDP.Graphics.D3D11ComInterop;

namespace HvRDP.Tests;

[TestClass]
public sealed unsafe class AdapterSelectionTests
{
    [TestMethod]
    public void PrimaryProxyDoesNotHidePhysicalAdaptersOrEndEnumeration()
    {
        AdapterCandidate[] entries =
        [
            new(1, 0, 0x342, OutputRole.Primary), // IDD backed by a GPU with the same name and memory
            new(2, 0, 0x231b, OutputRole.Headless),
            new(3, 0, 0x713, OutputRole.Primary),
            new(4, 0, 0x2323, OutputRole.Secondary),
            new(5, 0, 0x342, OutputRole.Secondary),
            new(6, DXGI_ADAPTER_FLAG_SOFTWARE, 0x105, OutputRole.Primary),
            new(7, 0, 0x1, OutputRole.Headless)
        ];
        CollectionAssert.AreEqual(new[] { 2, 3, 1, 6 }, RankHardwareAdapters(entries));
    }

    [TestMethod]
    public void PreferredAdapterLuidRanksMatchingHardwareCandidateFirstAndIgnoresIneligibleCandidates()
    {
        AdapterCandidate[] entries =
        [
            new(1, 0, 0x342, OutputRole.Primary), // indirect display proxy
            new(2, 0, 0x231b, OutputRole.Headless),
            new(3, 0, 0x713, OutputRole.Primary),
            new(4, 0, 0x2323, OutputRole.Secondary),
            new(5, DXGI_ADAPTER_FLAG_SOFTWARE, 0x105, OutputRole.Primary)
        ];

        CollectionAssert.AreEqual(new[] { 3, 2, 1 }, RankHardwareAdapters(entries, preferredLuid: 4));
        CollectionAssert.AreEqual(new[] { 1, 2, 3 }, RankHardwareAdapters(entries, preferredLuid: 2));
        CollectionAssert.AreEqual(new[] { 2, 3, 1 }, RankHardwareAdapters(entries, preferredLuid: 1));
        CollectionAssert.AreEqual(new[] { 2, 3, 1 }, RankHardwareAdapters(entries, preferredLuid: 5));
        CollectionAssert.AreEqual(new[] { 2, 3, 1 }, RankHardwareAdapters(entries, preferredLuid: 999));
        CollectionAssert.AreEqual(new[] { 2, 3, 1 }, RankHardwareAdapters(entries, preferredLuid: 0));
    }

    [TestMethod]
    public void NonRenderIndirectComputeOnlySoftwareAndRemoteEntriesAreExcludedIndependently()
    {
        AdapterCandidate[] entries =
        [
            new(1, 0, 2, OutputRole.Primary),
            new(2, 0, 0x41, OutputRole.Primary),
            new(3, 0, 0x801, OutputRole.Primary),
            new(4, 0, 5, OutputRole.Primary),
            new(5, DXGI_ADAPTER_FLAG_SOFTWARE, null, OutputRole.Primary),
            new(6, 1, 1, OutputRole.Primary),
            new(7, 0, 0, OutputRole.Headless)
        ];
        Assert.IsEmpty(RankHardwareAdapters(entries));
    }

    [TestMethod]
    public void FullLuidChoosesBestEligibleDuplicateAndUnknownTypeRanksLast()
    {
        long other = new Luid { HighPart = -1, LowPart = 42 }.ToInt64();
        Assert.AreEqual(unchecked((long)0xffffffff0000002a), other);
        AdapterCandidate[] entries =
        [
            new(42, 0, 0x342, OutputRole.Primary),
            new(43, 0, null, OutputRole.Primary),
            new(42, 0, 1, OutputRole.Headless),
            new(other, 0, 1, OutputRole.Headless),
            new(42, 0, 1, OutputRole.Secondary),
            new(42, 0, 1, OutputRole.Secondary),
            new(44, 0, 1, OutputRole.Unknown),
            new(other, 0, null, OutputRole.Primary)
        ];
        CollectionAssert.AreEqual(new[] { 4, 3, 6, 1 }, RankHardwareAdapters(entries));
    }

    [TestMethod]
    public void HeadlessCardsSurviveMissingKmtAndPreserveDxgiOrder()
    {
        AdapterCandidate[] entries =
        [
            new(10, 0, null, OutputRole.Headless),
            new(2, 0, null, OutputRole.Headless),
            new(3, 0, null, OutputRole.Headless)
        ];
        CollectionAssert.AreEqual(new[] { 0, 1, 2 }, RankHardwareAdapters(entries));
        Assert.IsEmpty(RankHardwareAdapters([]));
    }

    [TestMethod]
    public void OnlyAttachedNonemptyRectanglesContainingTheOriginGetPrimaryPriority()
    {
        DXGI_OUTPUT_DESC output = new() { DesktopCoordinates = new() { Right = 1280, Bottom = 720 } };
        Assert.AreEqual(OutputRole.Headless, ClassifyOutput(output));
        output.AttachedToDesktop = 1;
        Assert.AreEqual(OutputRole.Primary, ClassifyOutput(output));
        output.DesktopCoordinates = new() { Left = -1920, Right = 0, Top = -100, Bottom = 980 };
        Assert.AreEqual(OutputRole.Secondary, ClassifyOutput(output));
        output.DesktopCoordinates.Right = 1;
        Assert.AreEqual(OutputRole.Primary, ClassifyOutput(output));
        output.DesktopCoordinates.Bottom = 0;
        Assert.AreEqual(OutputRole.Secondary, ClassifyOutput(output));
        output.DesktopCoordinates.Bottom = output.DesktopCoordinates.Top;
        Assert.AreEqual(OutputRole.Headless, ClassifyOutput(output));
    }

    [TestMethod]
    public void OptionalDownsamplingIsAllowedButNonRealtimeRequiredDownsamplingAndUnsupportedAreRejected()
    {
        Assert.IsTrue(SupportsRealtimeDecode(0));
        Assert.IsTrue(SupportsRealtimeDecode(1));
        Assert.IsTrue(SupportsRealtimeDecode(5));
        Assert.IsFalse(SupportsRealtimeDecode(3));
        Assert.IsFalse(SupportsRealtimeDecode(8));
        Assert.IsFalse(SupportsRealtimeDecode(0x10));
        Assert.IsFalse(CheckDecoderSupport(null, D3D11_DECODER_PROFILE_H264_VLD_NOFGT, 3840, 2160, out int count, out uint caps));
        Assert.AreEqual(0, count);
        Assert.AreEqual(0u, caps);
    }

    // Stack-local COM doubles exercise failure exits that a healthy driver cannot reproduce.
    // The first profile and first config always fail to exercise continuation by index.
    private enum ProbeCase
    {
        Ready, RenderOnly, NoProfile, NoFormat, FormatError, CountError, ZeroCount, Overflow,
        Unreadable, NoCapsInterface, Wddm13NoInterface, CapsError, NonRealtime, RequiresDownsampling, Unsupported
    }

    private struct ProbeDevice
    {
        public void** Table;
        public ProbeCase Scenario;
        public uint References;
        public int ConfigReads;
        public int CapsReads;
    }

    [TestMethod]
    public void VideoProbeChecksEachGateAndBalancesReferencesEvenWhenTheDriverFails()
    {
        void** table = stackalloc void*[39];
        table[0] = (delegate* unmanaged[Stdcall]<ProbeDevice*, Guid*, void**, int>)&Query;
        table[2] = (delegate* unmanaged[Stdcall]<ProbeDevice*, uint>)&Release;
        table[11] = (delegate* unmanaged[Stdcall]<ProbeDevice*, uint>)&Profiles;
        table[12] = (delegate* unmanaged[Stdcall]<ProbeDevice*, uint, Guid*, int>)&Profile;
        table[13] = (delegate* unmanaged[Stdcall]<ProbeDevice*, Guid*, uint, int*, int>)&Format;
        table[14] = (delegate* unmanaged[Stdcall]<ProbeDevice*, D3D11_VIDEO_DECODER_DESC*, uint*, int>)&Count;
        table[15] = (delegate* unmanaged[Stdcall]<ProbeDevice*, D3D11_VIDEO_DECODER_DESC*, uint, D3D11_VIDEO_DECODER_CONFIG*, int>)&Config;
        table[21] = (delegate* unmanaged[Stdcall]<ProbeDevice*, Guid*, uint, uint, DXGI_RATIONAL*, uint, Guid*, uint*, int>)&Caps;
        table[38] = (delegate* unmanaged[Stdcall]<ProbeDevice*, uint>)&Flags;

        foreach (ProbeCase scenario in Enum.GetValues<ProbeCase>())
        {
            ProbeDevice device = new() { Table = table, Scenario = scenario, References = 1 };
            bool ok = CheckDecoderSupport(&device, D3D11_DECODER_PROFILE_HEVC_VLD_MAIN, 7680, 4320, out int count, out uint caps);
            string message = scenario.ToString();
            bool readsConfig = scenario is ProbeCase.Ready or ProbeCase.Unreadable or ProbeCase.NoCapsInterface
                or ProbeCase.Wddm13NoInterface or ProbeCase.CapsError or ProbeCase.NonRealtime or ProbeCase.RequiresDownsampling or ProbeCase.Unsupported;
            bool readsCaps = readsConfig && scenario is not (ProbeCase.Unreadable or ProbeCase.NoCapsInterface or ProbeCase.Wddm13NoInterface);
            Assert.AreEqual(scenario == ProbeCase.Ready, ok, message);
            Assert.AreEqual(readsConfig ? 2 : 0, count, message);
            Assert.AreEqual(readsConfig ? 2 : 0, device.ConfigReads, message);
            Assert.AreEqual(readsCaps ? 1 : 0, device.CapsReads, message);
            uint expectedCaps = scenario switch
            {
                ProbeCase.Ready => 1, ProbeCase.NonRealtime => 3,
                ProbeCase.RequiresDownsampling => 8, ProbeCase.Unsupported => 16, _ => 0
            };
            Assert.AreEqual(expectedCaps, caps, message);
            Assert.AreEqual(1u, device.References, message);
        }

        // Legacy WDDM 1.3 hosts return E_NOINTERFACE for ID3D11VideoDevice1; allow <= 4096x2304 once config is readable.
        ProbeDevice legacy = new() { Table = table, Scenario = ProbeCase.Wddm13NoInterface, References = 1 };
        Assert.IsTrue(CheckDecoderSupport(&legacy, D3D11_DECODER_PROFILE_HEVC_VLD_MAIN, 4096, 2304, out int legacyCount, out uint legacyCaps));
        Assert.AreEqual(2, legacyCount);
        Assert.AreEqual(0u, legacyCaps);
        Assert.AreEqual(1u, legacy.References);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int Query(ProbeDevice* d, Guid* iid, void** result)
    {
        if (*iid == IID_ID3D11VideoDevice1)
        {
            if (d->Scenario == ProbeCase.NoCapsInterface) return E_FAIL;
            if (d->Scenario == ProbeCase.Wddm13NoInterface) return unchecked((int)0x80004002);
        }
        else if (*iid != IID_ID3D11VideoDevice)
        {
            return E_FAIL;
        }
        d->References++;
        *result = d;
        return S_OK;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static uint Release(ProbeDevice* d) => --d->References;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static uint Flags(ProbeDevice* d) => d->Scenario == ProbeCase.RenderOnly ? 0 : D3D11_CREATE_DEVICE_VIDEO_SUPPORT;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static uint Profiles(ProbeDevice* d) => 2;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int Profile(ProbeDevice* d, uint index, Guid* profile)
    {
        *profile = d->Scenario == ProbeCase.NoProfile ? D3D11_DECODER_PROFILE_H264_VLD_NOFGT : D3D11_DECODER_PROFILE_HEVC_VLD_MAIN;
        return index == 1 ? S_OK : E_FAIL;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int Format(ProbeDevice* d, Guid* profile, uint format, int* supported)
    {
        *supported = d->Scenario == ProbeCase.NoFormat ? 0 : 0x100;
        return d->Scenario != ProbeCase.FormatError && format == DXGI_FORMAT_NV12 &&
            *profile == D3D11_DECODER_PROFILE_HEVC_VLD_MAIN ? S_OK : E_FAIL;
    }

    private static bool Matches(ProbeDevice* d, D3D11_VIDEO_DECODER_DESC* desc) =>
        desc->Guid == D3D11_DECODER_PROFILE_HEVC_VLD_MAIN && desc->OutputFormat == DXGI_FORMAT_NV12 &&
        ((desc->SampleWidth == 7680 && desc->SampleHeight == 4320) ||
         (d->Scenario == ProbeCase.Wddm13NoInterface && desc->SampleWidth == 4096 && desc->SampleHeight == 2304));

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int Count(ProbeDevice* d, D3D11_VIDEO_DECODER_DESC* desc, uint* count)
    {
        *count = d->Scenario switch { ProbeCase.ZeroCount => 0, ProbeCase.Overflow => uint.MaxValue, _ => 2 };
        return Matches(d, desc) && d->Scenario != ProbeCase.CountError ? S_OK : E_FAIL;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int Config(ProbeDevice* d, D3D11_VIDEO_DECODER_DESC* desc, uint index, D3D11_VIDEO_DECODER_CONFIG* config)
    {
        d->ConfigReads++;
        *config = default;
        return Matches(d, desc) && index == 1 && d->Scenario != ProbeCase.Unreadable ? S_OK : E_FAIL;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int Caps(ProbeDevice* d, Guid* profile, uint width, uint height, DXGI_RATIONAL* rate,
        uint bitRate, Guid* crypto, uint* caps)
    {
        d->CapsReads++;
        *caps = d->Scenario switch
        {
            ProbeCase.NonRealtime => 3, ProbeCase.RequiresDownsampling => 8, ProbeCase.Unsupported => 16, _ => 1
        };
        return d->Scenario != ProbeCase.CapsError && *profile == D3D11_DECODER_PROFILE_HEVC_VLD_MAIN &&
            width == 7680 && height == 4320 && rate->Numerator == 60 && rate->Denominator == 1 &&
            bitRate == 20_000_000 && crypto == null ? S_OK : E_FAIL;
    }

    [TestMethod, DoNotParallelize, TestCategory("HardwareGpu")]
    public void HostTopologyFiltersIndirectDisplaysAndProbesEveryAvailableVideoDevice()
    {
        Assert.IsTrue(EnsureLoaded());
        void* factory = null;
        void* first = null;
        nint[] adapters = [];
        try
        {
            CheckResult(CreateDXGIFactory1(out factory));
            var expected = ReadHostTopology(factory);
            adapters = EnumerateHardwareAdapterCandidates();
            first = PickDisplayHardwareAdapter();
            if (!Factory1_IsCurrent(factory)) Assert.Inconclusive("显示拓扑已变化。");

            var actual = new HashSet<long>();
            int probed = 0;
            foreach (nint entry in adapters)
            {
                void* adapter = (void*)entry;
                CheckResult(Adapter1_GetDesc1(adapter, out var desc));
                long luid = desc.AdapterLuid.ToInt64();
                Assert.IsTrue(actual.Add(luid), $"Duplicate LUID {luid:X16}");
                Assert.Contains(luid, expected);
                if (ProbeAdapter(adapter, luid)) probed++;
            }
            CollectionAssert.AreEquivalent(expected.ToArray(), actual.ToArray());
            if (adapters.Length == 0)
            {
                Assert.IsTrue(first == null);
                Assert.Inconclusive("宿主没有可用的硬件适配器。");
            }
            Assert.IsTrue(first != null);
            CheckResult(Adapter1_GetDesc1(first, out var picked));
            CheckResult(Adapter1_GetDesc1((void*)adapters[0], out var preferred));
            Assert.AreEqual(preferred.AdapterLuid.ToInt64(), picked.AdapterLuid.ToInt64());
            if (probed == 0) Assert.Inconclusive("宿主未提供 D3D11 视频设备。");
        }
        finally
        {
            SafeRelease(ref first);
            foreach (nint adapter in adapters) ReleaseRaw((void*)adapter);
            SafeRelease(ref factory);
        }
    }

    private static HashSet<long> ReadHostTopology(void* factory)
    {
        var eligible = new HashSet<long>();
        bool missingType = false;
        for (uint i = 0; ; i++)
        {
            int hr = Factory1_EnumAdapters1(factory, i, out void* adapter);
            try
            {
                if (hr == DXGI_ERROR_NOT_FOUND) break;
                CheckResult(hr);
                CheckResult(Adapter1_GetDesc1(adapter, out var desc));
                long luid = desc.AdapterLuid.ToInt64();
                uint? type = QueryAdapterType(desc.AdapterLuid);
                missingType |= (desc.Flags & 3) == 0 && !type.HasValue;
                // Independently check the SDK bits for render, software, indirect and compute-only.
                bool include = (desc.Flags & 3) == 0 && (type == null || (type & 0x845) == 1);
                if (include) eligible.Add(luid);
                var name = new ReadOnlySpan<char>(desc.Description, 128).TrimEnd('\0');
                Console.WriteLine($"DXGI #{i} {name} LUID={luid:X16} VRAM={desc.DedicatedVideoMemory} " +
                    $"flags=0x{desc.Flags:X} KMT={type:X} output={GetOutputRole(adapter)} include={include}");
            }
            finally { SafeRelease(ref adapter); }
        }
        if (missingType) Assert.Inconclusive("无法确认宿主全部硬件候选的 KMT 类型。");
        return eligible;
    }

    private static bool ProbeAdapter(void* adapter, long luid)
    {
        void* device = null, context = null, dxgi = null, actual = null;
        try
        {
            const uint flags = D3D11_CREATE_DEVICE_BGRA_SUPPORT | D3D11_CREATE_DEVICE_VIDEO_SUPPORT;
            int hr = D3D11CreateDevice(adapter, D3D_DRIVER_TYPE_UNKNOWN, flags,
                [D3D_FEATURE_LEVEL_11_1, D3D_FEATURE_LEVEL_11_0], out device, out uint level, out context);
            Console.WriteLine($"LUID={luid:X16} create=0x{hr:X8} feature=0x{level:X}");
            if (Failed(hr)) return false;
            Assert.IsTrue(device != null && context != null);
            Assert.AreEqual(flags, Device_GetCreationFlags(device) & flags);
            CheckResult(QueryInterface(device, IID_IDXGIDevice, out dxgi));
            CheckResult(DxgiDevice_GetAdapter(dxgi, out actual));
            CheckResult(Adapter_GetDesc(actual, out var desc));
            Assert.AreEqual(luid, desc.AdapterLuid.ToInt64());

            Assert.IsFalse(CheckDecoderSupport(device, D3D11_DECODER_PROFILE_H264_VLD_NOFGT, 0, 2160, out _, out _));
            Assert.IsFalse(CheckDecoderSupport(device, Guid.Empty, 3840, 2160, out _, out _));
            ProbePoint(device, D3D11_DECODER_PROFILE_H264_VLD_NOFGT, 3840, 2160);
            ProbePoint(device, D3D11_DECODER_PROFILE_H264_VLD_NOFGT, 4112, 2160);
            ProbePoint(device, D3D11_DECODER_PROFILE_HEVC_VLD_MAIN, 3840, 2160);
            ProbePoint(device, D3D11_DECODER_PROFILE_HEVC_VLD_MAIN, 7680, 4320);
            Assert.AreEqual(CheckDecoderSupport(device, D3D11_DECODER_PROFILE_HEVC_VLD_MAIN, 1920, 1080, out _, out _),
                DeviceSupportsHevcVldMain(device));
            return true;
        }
        finally
        {
            SafeRelease(ref actual);
            SafeRelease(ref dxgi);
            SafeRelease(ref context);
            uint refs = SafeRelease(ref device);
            Console.WriteLine($"LUID={luid:X16} remaining device refs={refs}");
            Assert.AreEqual(0u, refs);
        }
    }

    private static void ProbePoint(void* device, Guid profile, uint width, uint height)
    {
        bool realtime = CheckDecoderSupport(device, profile, width, height, out int count, out uint caps);
        string name = profile == D3D11_DECODER_PROFILE_HEVC_VLD_MAIN ? "HEVC" : "H.264";
        Console.WriteLine($"  {name} {width}x{height} configCount={count} decoderCaps=0x{caps:X} realtime={realtime}");
        void* video = null, video1 = null;
        try
        {
            if (Failed(QueryInterface(device, IID_ID3D11VideoDevice, out video)) || video == null ||
                Failed(VideoDevice_CheckVideoDecoderFormat(video, profile, DXGI_FORMAT_NV12, out bool nv12)) || !nv12)
            {
                Assert.IsFalse(realtime);
                Assert.AreEqual(0, count);
                return;
            }
            D3D11_VIDEO_DECODER_DESC desc = new()
            {
                Guid = profile, SampleWidth = width, SampleHeight = height, OutputFormat = DXGI_FORMAT_NV12
            };
            int hr = VideoDevice_GetVideoDecoderConfigCount(video, desc, out uint reported);
            if (count == 0) Console.WriteLine($"    GetVideoDecoderConfigCount hr=0x{hr:X8} raw={reported}");
            Assert.AreEqual(Failed(hr) ? 0u : reported, (uint)count);
            if (count == 0 || Failed(QueryInterface(device, IID_ID3D11VideoDevice1, out video1)) || video1 == null)
            {
                Assert.IsFalse(realtime);
                return;
            }
            bool readable = false;
            for (uint i = 0; i < count && !readable; i++)
                readable = Succeeded(VideoDevice_GetVideoDecoderConfig(video, desc, i, out _));
            DXGI_RATIONAL rate = new() { Numerator = 60, Denominator = 1 };
            hr = VideoDevice1_GetVideoDecoderCaps(video1, profile, width, height, rate, 20_000_000, null, out uint raw);
            Assert.AreEqual(readable && Succeeded(hr) ? raw : 0u, caps);
            Assert.AreEqual(readable && Succeeded(hr) && (raw & 0x1a) == 0, realtime);
        }
        finally
        {
            SafeRelease(ref video1);
            SafeRelease(ref video);
        }
    }

    private static void CheckResult(int hr) => Assert.IsTrue(Succeeded(hr), $"HRESULT 0x{hr:X8}");
}

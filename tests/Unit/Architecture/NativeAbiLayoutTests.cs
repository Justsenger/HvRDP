using System.Reflection;
using System.Runtime.InteropServices;
using HvRDP.Channels;
using HvRDP.Graphics;
using HvRDP.Security;
using HvRDP.Transport;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using static HvRDP.Graphics.D3D11ComInterop;

namespace HvRDP.Tests;

[TestClass]
public sealed unsafe class NativeAbiLayoutTests
{
    private static int ManagedSize<T>() where T : unmanaged => sizeof(T);

    [TestMethod]
    public void NativeStructuresMatchWindowsFieldOffsetsAndSizes()
    {
        int p = IntPtr.Size;
        var checkedTypes = new HashSet<string>();
        // Windows uses 32-bit DWORD and LONG on both pointer widths.
        void Check(Type owner, string name, int size, string fields, params int[] offsets)
        {
            Type type = owner.GetNestedType(name, BindingFlags.NonPublic)!;
            Assert.IsNotNull(type, name);
            Assert.IsTrue(checkedTypes.Add(owner.Name + "." + name));
            Assert.IsTrue(type.IsLayoutSequential);
            var managed = typeof(NativeAbiLayoutTests).GetMethod(nameof(ManagedSize), BindingFlags.Static | BindingFlags.NonPublic)!;
            Assert.AreEqual(size, (int)managed.MakeGenericMethod(type).Invoke(null, null)!, name);
            Assert.AreEqual(size, Marshal.SizeOf(type), name);
            var names = fields.Split(' ');
            Assert.AreEqual(names.Length, offsets.Length, name);
            CollectionAssert.AreEquivalent(names, type.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                .Select(f => f.Name).ToArray(), name);
            for (int i = 0; i < names.Length; i++)
                Assert.AreEqual(offsets[i], Marshal.OffsetOf(type, names[i]).ToInt32(), $"{name}.{names[i]}");
        }

        var gfx = typeof(D3D11ComInterop);
        Check(gfx, nameof(DXGI_RATIONAL), 8, "Numerator Denominator", 0, 4);
        Check(gfx, nameof(D3D11_VIDEO_DECODER_DESC), 28, "Guid SampleWidth SampleHeight OutputFormat", 0, 16, 20, 24);
        Check(gfx, nameof(D3D11_VIDEO_DECODER_CONFIG), 100,
            "guidConfigBitstreamEncryption guidConfigMBcontrolEncryption guidConfigResidDiffEncryption " +
            "ConfigBitstreamRaw ConfigMBcontrolRasterOrder ConfigResidDiffHost ConfigSpatialResid8 ConfigResid8Subtraction " +
            "ConfigSpatialHost8or9Clipping ConfigSpatialResidInterleaved ConfigIntraResidUnsigned ConfigResidDiffAccelerator " +
            "ConfigHostInverseScan ConfigSpecificIDCT Config4GroupedCoefs ConfigMinRenderTargetBuffCount ConfigDecoderSpecific",
            0, 16, 32, 48, 52, 56, 60, 64, 68, 72, 76, 80, 84, 88, 92, 96, 98);
        Check(gfx, nameof(DXGI_SAMPLE_DESC), 8, "Count Quality", 0, 4);
        Check(gfx, nameof(D3D11_TEXTURE2D_DESC), 44,
            "Width Height MipLevels ArraySize Format SampleDesc Usage BindFlags CPUAccessFlags MiscFlags",
            0, 4, 8, 12, 16, 20, 28, 32, 36, 40);
        Check(gfx, nameof(D3D11_BUFFER_DESC), 24, "ByteWidth Usage BindFlags CPUAccessFlags MiscFlags StructureByteStride",
            0, 4, 8, 12, 16, 20);
        Check(gfx, nameof(D3D11_RASTERIZER_DESC), 40,
            "FillMode CullMode FrontCounterClockwise DepthBias DepthBiasClamp SlopeScaledDepthBias DepthClipEnable ScissorEnable MultisampleEnable AntialiasedLineEnable",
            0, 4, 8, 12, 16, 20, 24, 28, 32, 36);
        Check(gfx, nameof(D3D11_TEX2D_SRV), 8, "MostDetailedMip MipLevels", 0, 4);
        Check(gfx, nameof(D3D11_SHADER_RESOURCE_VIEW_DESC), 24, "Format ViewDimension Texture2D ReservedTail", 0, 4, 8, 16);
        Check(gfx, nameof(D3D11_VIEWPORT), 24, "TopLeftX TopLeftY Width Height MinDepth MaxDepth", 0, 4, 8, 12, 16, 20);
        Check(gfx, nameof(D3D11_BOX), 24, "Left Top Front Right Bottom Back", 0, 4, 8, 12, 16, 20);
        Check(gfx, nameof(D3D11_MAPPED_SUBRESOURCE), p + 8, "pData RowPitch DepthPitch", 0, p, p + 4);
        Check(gfx, nameof(GfxParamsCB), 32, "DstLeft DstTop DstRight DstBottom SurfW SurfH ExtraZ ExtraW", 0, 4, 8, 12, 16, 20, 24, 28);
        Check(gfx, nameof(Luid), 8, "LowPart HighPart", 0, 4);
        Check(gfx, nameof(D3DKMT_OPENADAPTERFROMLUID), 12, "AdapterLuid hAdapter", 0, 8);
        Check(gfx, nameof(D3DKMT_QUERYADAPTERINFO), p == 8 ? 24 : 16,
            "hAdapter Type pPrivateDriverData PrivateDriverDataSize", 0, 4, 8, 8 + p);
        Check(gfx, nameof(D3DKMT_CLOSEADAPTER), 4, "hAdapter", 0);
        Check(gfx, nameof(Win32Rect), 16, "Left Top Right Bottom", 0, 4, 8, 12);
        const string adapter = "Description VendorId DeviceId SubSysId Revision DedicatedVideoMemory DedicatedSystemMemory SharedSystemMemory AdapterLuid";
        Check(gfx, nameof(DXGI_ADAPTER_DESC), p == 8 ? 304 : 292, adapter,
            0, 256, 260, 264, 268, 272, 272 + p, 272 + 2 * p, 272 + 3 * p);
        Check(gfx, nameof(DXGI_ADAPTER_DESC1), p == 8 ? 312 : 296, adapter + " Flags",
            0, 256, 260, 264, 268, 272, 272 + p, 272 + 2 * p, 272 + 3 * p, 280 + 3 * p);
        Check(gfx, nameof(DXGI_OUTPUT_DESC), 88 + p, "DeviceName DesktopCoordinates AttachedToDesktop Rotation Monitor", 0, 64, 80, 84, 88);
        Check(gfx, nameof(MFT_REGISTER_TYPE_INFO), 32, "guidMajorType guidSubtype", 0, 16);
        Check(gfx, nameof(MFT_OUTPUT_STREAM_INFO), 12, "dwFlags cbSize cbAlignment", 0, 4, 8);
        Check(gfx, nameof(MFT_OUTPUT_DATA_BUFFER), 4 * p, "dwStreamID pSample dwStatus pEvents", 0, p, 2 * p, 3 * p);
        Check(gfx, nameof(MFOffset), 4, "Fract Value", 0, 2);
        Check(gfx, nameof(MFVideoArea), 16, "OffsetX OffsetY Width Height", 0, 4, 8, 12);
        Check(gfx, nameof(ComVariant), 8 + 2 * p, "vt wReserved1 wReserved2 wReserved3 ulValOrPtr0 ptr1", 0, 2, 4, 6, 8, 8 + p);

        var sspi = typeof(CredSspClient);
        Check(sspi, "SecHandle", 2 * p, "dwLower dwUpper", 0, p);
        Check(sspi, "SecBuffer", 8 + p, "cbBuffer BufferType pvBuffer", 0, 4, 8);
        Check(sspi, "SecBufferDesc", 8 + p, "ulVersion cBuffers pBuffers", 0, 4, 8);
        Check(sspi, "SecPkgContext_Sizes", 16, "cbMaxToken cbMaxSignature cbBlockSize cbSecurityTrailer", 0, 4, 8, 12);

        Check(typeof(FbrBasicChannel), "SID_AND_ATTRIBUTES", 2 * p, "Sid Attributes", 0, p);
        Check(typeof(FbrBasicChannel), "SYSTEM_INFO", 24 + 3 * p,
            "dwOemId dwPageSize lpMinimumApplicationAddress lpMaximumApplicationAddress dwActiveProcessorMask dwNumberOfProcessors dwProcessorType dwAllocationGranularity wProcessorLevel wProcessorRevision",
            0, 4, 8, 8 + p, 8 + 2 * p, 8 + 3 * p, 12 + 3 * p, 16 + 3 * p, 20 + 3 * p, 22 + 3 * p);

        var peer = typeof(VmmsPeerVerifier);
        Check(peer, "SERVICE_STATUS_PROCESS", 36,
            "dwServiceType dwCurrentState dwControlsAccepted dwWin32ExitCode dwServiceSpecificExitCode dwCheckPoint dwWaitHint dwProcessId dwServiceFlags",
            0, 4, 8, 12, 16, 20, 24, 28, 32);
        Check(peer, "MIB_TCPROW_OWNER_PID", 24, "dwState dwLocalAddr dwLocalPort dwRemoteAddr dwRemotePort dwOwningPid", 0, 4, 8, 12, 16, 20);
        Check(peer, "MIB_TCP6ROW_OWNER_PID", 56,
            "ucLocalAddr dwLocalScopeId dwLocalPort ucRemoteAddr dwRemoteScopeId dwRemotePort dwState dwOwningPid",
            0, 16, 20, 24, 40, 44, 48, 52);

        // Sequential layout is implicit on many managed structs. Inspect explicit source attributes.
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "HvRDP.slnx"))) root = root.Parent;
        Assert.IsNotNull(root);
        var declared = new List<string>();
        foreach (string path in Directory.EnumerateFiles(Path.Combine(root.FullName, "src"), "*.cs", SearchOption.AllDirectories))
        {
            string source = File.ReadAllText(path);
            if (!source.Contains("StructLayout", StringComparison.Ordinal)) continue;
            foreach (var attribute in CSharpSyntaxTree.ParseText(source).GetRoot().DescendantNodes().OfType<AttributeSyntax>())
            {
                if (attribute.Name.ToString().Split('.').Last() is not ("StructLayout" or "StructLayoutAttribute")) continue;
                declared.Add(string.Join(".", attribute.Ancestors().OfType<TypeDeclarationSyntax>().Reverse().Select(t => t.Identifier.ValueText)));
            }
        }
        CollectionAssert.AreEquivalent(declared, checkedTypes.ToArray());
    }

    private static void CheckResult(int hr, [System.Runtime.CompilerServices.CallerArgumentExpression(nameof(hr))] string? expression = null)
        => Assert.IsTrue(Succeeded(hr), $"{expression} returned 0x{hr:X8}");

    [TestMethod]
    public void InterfaceIdentifiersMatchWindowsSdk()
    {
        // Keep coverage for interfaces that depend on a hardware decoder or shared textures.
        var expected = new Dictionary<string, Guid>
        {
            [nameof(IID_ID3D10Multithread)] = new("9b7e4e00-342c-4106-a19f-4f2704f689f0"),
            [nameof(IID_ID3D11Device1)] = new("a04bfb29-08ef-43d6-a49c-a9bdbdcbe686"),
            [nameof(IID_ID3D11DeviceChild)] = new("1841e5c8-16b0-489b-bcc8-44cfb0d5deae"),
            [nameof(IID_ID3D11VideoDevice)] = new("10ec4d5b-975a-4689-b9e4-d0aac30fe333"),
            [nameof(IID_ID3D11VideoDevice1)] = new("29da1d51-1321-4454-804b-f5fc9f861f0f"),
            [nameof(IID_ID3D11Texture2D)] = new("6f15aaf2-d208-4e89-9ab4-489535d34f9c"),
            [nameof(IID_IDXGIDevice)] = new("54ec77fa-1377-44e6-8c32-88fd5f44c84c"),
            [nameof(IID_IDXGIFactory1)] = new("770aae78-f26f-4dba-a829-253c83d1b387"),
            [nameof(IID_IDXGIResource1)] = new("30961379-4609-4a41-998e-54fe567ee0c1"),
            [nameof(IID_IDXGIKeyedMutex)] = new("9d8e1289-d7b3-465f-8126-250e349af85d"),
            [nameof(IID_IMFDXGIBuffer)] = new("e7174cfa-1c9e-48b1-8866-626226bfc258"),
            [nameof(IID_IMFTransform)] = new("bf94c121-5b05-4e6f-8000-ba598961414d"),
            [nameof(IID_ICodecAPI)] = new("901db4c7-31ce-41a2-85dc-8fa0bf41b8da"),
        };
        var fields = typeof(D3D11ComInterop).GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
            .Where(f => f.Name.StartsWith("IID_", StringComparison.Ordinal)).ToArray();
        CollectionAssert.AreEquivalent(expected.Keys.ToArray(), fields.Select(f => f.Name).ToArray());
        foreach (var field in fields)
            Assert.AreEqual(expected[field.Name], (Guid)field.GetValue(null)!, field.Name);
    }

    private static void VerifyInterface(void* instance, Guid iid)
    {
        void* result = null;
        try
        {
            CheckResult(QueryInterface(instance, iid, out result));
            Assert.IsTrue(result != null);
        }
        finally { SafeRelease(ref result); }
    }

    [TestMethod, DoNotParallelize]
    public void HeadlessDeviceFactoryTextureAndMediaManagerUseRealComSlots()
    {
        Assert.IsTrue(EnsureLoaded());
        int init = CoInitializeEx(COINIT_MULTITHREADED);
        if (init != RPC_E_CHANGED_MODE) CheckResult(init);
        void* factory = null, adapter = null, device = null, context = null, dxgi = null, warpAdapter = null;
        void* texture = null, child = null, parent = null, manager = null, media = null, multithread = null;
        bool started = false;
        try
        {
            CheckResult(CreateDXGIFactory1(out factory));
            Assert.IsTrue(Factory1_IsCurrent(factory));
            VerifyInterface(factory, new Guid("770aae78-f26f-4dba-a829-253c83d1b387"));
            CheckResult(Factory1_EnumAdapters1(factory, 0, out adapter));
            CheckResult(Adapter1_GetDesc1(adapter, out var gpu));
            Assert.IsTrue(gpu.Description[0] != 0);

            CheckResult(D3D11CreateDevice(null, D3D_DRIVER_TYPE_WARP, D3D11_CREATE_DEVICE_BGRA_SUPPORT,
                [D3D_FEATURE_LEVEL_11_0], out device, out uint level, out context));
            Assert.AreEqual(D3D_FEATURE_LEVEL_11_0, level);
            Assert.IsTrue(context != null);
            Assert.AreNotEqual(0u, Device_GetCreationFlags(device) & D3D11_CREATE_DEVICE_BGRA_SUPPORT);
            CheckResult(Device_GetDeviceRemovedReason(device));
            VerifyInterface(device, IID_ID3D11Device1);
            CheckResult(QueryInterface(device, IID_ID3D10Multithread, out multithread));
            Multithread_SetProtected(multithread, true);
            CheckResult(QueryInterface(device, IID_IDXGIDevice, out dxgi));
            CheckResult(DxgiDevice_GetAdapter(dxgi, out warpAdapter));
            CheckResult(Adapter_GetDesc(warpAdapter, out var info));
            Assert.IsTrue(info.Description[0] != 0);

            var requested = new D3D11_TEXTURE2D_DESC
            {
                Width = 17, Height = 11, MipLevels = 1, ArraySize = 1,
                Format = DXGI_FORMAT_B8G8R8A8_UNORM, SampleDesc = new() { Count = 1 },
                BindFlags = D3D11_BIND_SHADER_RESOURCE
            };
            CheckResult(Device_CreateTexture2D(device, requested, out texture));
            CheckResult(QueryInterface(texture, IID_ID3D11DeviceChild, out child));
            DeviceChild_GetDevice(child, out parent);
            Assert.AreEqual((nint)device, (nint)parent);
            VerifyInterface(texture, IID_ID3D11Texture2D);
            VerifyInterface(texture, IID_IDXGIResource1);
            Texture2D_GetDesc(texture, out var observed);
            Assert.AreEqual(requested, observed);

            CheckResult(MFStartup());
            started = true;
            CheckResult(MFCreateDXGIDeviceManager(out uint token, out manager));
            VerifyInterface(manager, new Guid("eb533d5d-2db6-40f8-97a9-494692014f07"));
            CheckResult(DxgiManager_ResetDevice(manager, device, token));
            CheckResult(MFCreateMediaType(out media));
            VerifyInterface(media, new Guid("44ae0fa8-ea31-4109-8d2e-4cae4997c555"));
            CheckResult(Attributes_SetGUID(media, MF_MT_MAJOR_TYPE, MFMediaType_Video));
            CheckResult(Attributes_GetGUID(media, MF_MT_MAJOR_TYPE, out var major));
            Assert.AreEqual(MFMediaType_Video, major);
            const ulong size = (17ul << 32) | 11;
            CheckResult(Attributes_SetUINT64(media, MF_MT_FRAME_SIZE, size));
            CheckResult(Attributes_GetUINT64(media, MF_MT_FRAME_SIZE, out var actual));
            Assert.AreEqual(size, actual);
        }
        finally
        {
            SafeRelease(ref media);
            SafeRelease(ref manager);
            SafeRelease(ref parent);
            SafeRelease(ref child);
            SafeRelease(ref texture);
            SafeRelease(ref warpAdapter);
            SafeRelease(ref dxgi);
            SafeRelease(ref multithread);
            SafeRelease(ref context);
            SafeRelease(ref device);
            SafeRelease(ref adapter);
            SafeRelease(ref factory);
            if (started) MFShutdown();
            if (Succeeded(init)) CoUninitialize();
        }
    }
}

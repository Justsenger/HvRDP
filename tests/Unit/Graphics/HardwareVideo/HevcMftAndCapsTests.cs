using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using HvRDP.Channels;
using HvRDP.Graphics;
using HvRDP.Tests.GpuMemory;
using HvRDP.Tests.MultiplexingGfx;
using static HvRDP.Graphics.D3D11ComInterop;
using static HvRDP.Graphics.RdpgfxCapsFlags;
using static HvRDP.Graphics.RdpgfxCapVersions;
using static HvRDP.Tests.GpuMemory.Inspect;
using static HvRDP.Tests.MultiplexingGfx.GfxPdu;
using Decoder = HvRDP.Graphics.DxgiVideoMftDecoder;

namespace HvRDP.Tests;

[TestClass, DoNotParallelize]
public sealed unsafe class HevcMftAndCapsTests : TrackResources
{
    [TestMethod]
    [DataRow(S_OK, 0u, true)]
    [DataRow(S_OK, 1u, false)]
    [DataRow(S_OK, 2u, false)]
    [DataRow(MF_E_ATTRIBUTENOTFOUND, 0u, true)]
    [DataRow(E_FAIL, 0u, false)]
    [DataRow(S_FALSE, 0u, false)]
    public void EnumerationAndAttributeGateRequireSynchronousOperation(int hr, uint value, bool allowed)
    {
        Assert.AreEqual(0x51u, Decoder.HevcEnumerationFlags);
        Assert.AreEqual(allowed, Decoder.IsSynchronousHevc(hr, value));
    }

    [TestMethod]
    public void MixedPrefixesIncludeTheirOwnBytesAndPreserveEmulationPrevention()
    {
        ReadOnlySpan<byte> payload = [0,0,1,0x46,1,0x50, 0,0,0,1,0x40,1,0,0,3,1, 0,0,1,0x26,1,0x88];
        Span<byte> table = stackalloc byte[12];
        Assert.AreEqual(12, Decoder.ScanHevcNalLengths(payload, table));
        Assert.IsTrue(table.SequenceEqual((ReadOnlySpan<byte>)[6,0,0,0,10,0,0,0,6,0,0,0]));
        Assert.IsTrue(Decoder.ValidNalLengths(table, payload.Length));
        Assert.IsFalse(Decoder.ValidNalLengths(table, payload.Length + 1));
        Assert.IsFalse(Decoder.ValidNalLengths(table[..11], payload.Length));
        Assert.IsFalse(Decoder.ValidNalLengths([0,0,0,0], 0));
        Assert.IsTrue(Decoder.ValidNalLengths([0,0,0,0, 6,0,0,0], 6));
        Assert.IsFalse(Decoder.ValidNalLengths([255,255,255,255, 2,0,0,0], 1));
        Assert.AreEqual(0, Decoder.ScanHevcNalLengths(payload, table[..8]));
        Assert.AreEqual(0, Decoder.ScanHevcNalLengths([0,0,0,1,0x46], table));
        Assert.AreEqual(0, Decoder.ScanHevcNalLengths([0,0,1,0x46,1,0x10,0,0,1], table));
        Assert.AreEqual(0, Decoder.ScanHevcNalLengths([0x26,1,1], table));
    }

    [TestMethod]
    public void TableBudgetIsMeasuredInBytes()
    {
        var data = new byte[513 * 6];
        for (int i = 0; i < data.Length; i += 6)
            ((ReadOnlySpan<byte>)[0,0,1,0x26,1,0x88]).CopyTo(data.AsSpan(i));
        var lengths = new byte[2052];
        Assert.AreEqual(2048, Decoder.ScanHevcNalLengths(data.AsSpan(6), lengths));
        Assert.IsTrue(Decoder.ValidNalLengths(lengths.AsSpan(0, 2048), data.Length - 6));
        Assert.AreEqual(0, Decoder.ScanHevcNalLengths(data, lengths));
        Assert.IsFalse(Decoder.ValidNalLengths(lengths, data.Length));
    }

    [TestMethod]
    public void HevcExclusionPreservesAvcAndItsModeSpecificFlags()
    {
        foreach (var mode in new[] { HvRdpQualityMode.FrameRate, HvRdpQualityMode.Balanced })
        {
            _ = RdpgfxChannel.BuildCapsAdvertisePdu(mode, true, true, out var full);
            _ = RdpgfxChannel.BuildCapsAdvertisePdu(mode, true, false, out var avc);
            Assert.AreEqual(full.Count, avc.Count);
            for (int i = 0; i < full.Count; i++)
                Assert.AreEqual(full[i] with { Flags = full[i].Flags & ~HevcEnable }, avc[i]);

            using var rig = new GraphicsRig();
            Set(rig.Channel, "_lastAdvertised", avc);
            rig.Confirm(V115, full[^1].Flags);
            var allowed = Read<bool[]>(rig.Channel, "_allowedCodecs");
            Assert.IsTrue(allowed[RdpgfxCodecIds.Avc420] && allowed[RdpgfxCodecIds.Avc444] && allowed[RdpgfxCodecIds.Avc444V2]);
            Assert.IsFalse(allowed[RdpgfxCodecIds.Hevc420]);
            Assert.AreEqual(0u, Read<uint>(rig.Pipeline, "_confirmedCapsFlags") & HevcEnable);
        }
    }

    [TestMethod]
    public void InvalidConfirmationCannotPartiallyReplacePermissionsOrResurrectResetState()
    {
        using var rig = new GraphicsRig();
        rig.OfferVideo(HvRdpQualityMode.FrameRate);
        rig.Confirm(V112, AvcThinClient | HevcEnable);
        var allowed = Read<bool[]>(rig.Channel, "_allowedCodecs").ToArray();
        Assert.IsTrue(allowed[RdpgfxCodecIds.Hevc420]);
        foreach (var invalid in new[]
        {
            Confirmation(V115, 0), Confirmation(0, 0),
            Command(0x13, Confirmation(V115, AvcThinClient)[8..^1]),
            Command(0x13, [.. Confirmation(V101, 0)[8..12], 4,0,0,0, 0,0,0,0])
        })
        {
            Assert.ThrowsExactly<HvRdpProtocolException>(() => rig.Receive(invalid));
            Assert.AreEqual(V112, Read<uint>(rig.Channel, "_confirmedVersion"));
            Assert.AreEqual(AvcThinClient | HevcEnable, Read<uint>(rig.Channel, "_confirmedFlags"));
            CollectionAssert.AreEqual(allowed, Read<bool[]>(rig.Channel, "_allowedCodecs"));
            Assert.HasCount(1, rig.Updates);
        }
        rig.Receive(Command(0x1B));
        Assert.AreEqual(0u, Read<uint>(rig.Channel, "_confirmedVersion"));
        Assert.AreEqual(0u, Read<uint>(rig.Channel, "_confirmedFlags"));
        Assert.IsFalse(Read<bool[]>(rig.Channel, "_allowedCodecs").Any(x => x));
        rig.Confirm(V112, HevcEnable);
        Assert.IsFalse(Read<bool[]>(rig.Channel, "_allowedCodecs")[RdpgfxCodecIds.Hevc420]);
    }

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "InitDxgiMft")]
    private static extern bool Init(Decoder decoder, void* manager, uint w, uint h, bool hevc);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "FeedHevcSample")]
    private static extern bool FeedHevc(Decoder decoder, ReadOnlySpan<byte> payload, ulong pts, bool replay);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "FeedH264Sample")]
    private static extern bool FeedAvc(Decoder decoder, ReadOnlySpan<byte> payload, ulong pts);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "ReadOutput")]
    private static extern Decoder.OutputStep Pull(Decoder decoder, void* device, void* context,
        ref Nv12GpuTexture target, ReadOnlySpan<byte> payload, bool hevc, ref bool changed, ref bool retried);

    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "get_HevcIdr2")]
    private static extern ReadOnlySpan<byte> Red(D3D11AndRdpgfxPipelineTests? owner = null);

    private static void WithDevice(Action<D3D11Backend> test)
    {
        var gpu = new D3D11Backend(new object(), false, false, false);
        try
        {
            Assert.IsTrue(gpu.IsHardwareD3D11 && PointerValue(gpu, "_dxgiMgr") != 0);
            test(gpu);
        }
        finally
        {
            gpu.ReleaseD3D11Objects();
            Assert.AreEqual(0u, gpu.DeviceRefsAfterRelease);
        }
    }

    private static void LogTransform(Decoder decoder)
    {
        void* mft = (void*)PointerValue(decoder, "_mft");
        nint processInput = (nint)(*(void***)mft)[24];
        using var process = Process.GetCurrentProcess();
        foreach (ProcessModule module in process.Modules)
        {
            if ((nuint)(processInput - module.BaseAddress) >= (nuint)module.ModuleMemorySize) continue;
            using var file = File.OpenRead(module.FileName);
            Console.WriteLine($"{module.ModuleName} {module.FileVersionInfo.FileVersion} {Convert.ToHexString(SHA256.HashData(file))} ProcessInput RVA=0x{processInput - module.BaseAddress:X}");
            break;
        }
        Assert.AreEqual(S_OK, Transform_GetAttributes(mft, out void* attrs));
        try
        {
            int hr = Attributes_GetUINT32(attrs, MF_TRANSFORM_ASYNC, out uint asyncValue);
            Assert.IsTrue(Decoder.IsSynchronousHevc(hr, asyncValue));
            int latencyHr = Attributes_GetUINT32(attrs, CODECAPI_AVLowLatencyMode, out uint latency);
            Console.WriteLine($"ASYNC=0x{hr:X8}/{asyncValue}, attribute latency=0x{latencyHr:X8}/{latency}");
        }
        finally { SafeRelease(ref attrs); }
        int apiHr = QueryInterface(mft, IID_ICodecAPI, out void* api);
        Console.WriteLine($"QueryInterface(ICodecAPI)=0x{apiHr:X8}");
        if (Succeeded(apiHr) && api != null)
        {
            try
            {
                int supported = CodecApi_IsSupported(api, CODECAPI_AVLowLatencyMode);
                if (supported == S_OK)
                {
                    Assert.AreEqual(S_OK, CodecApi_GetUint32(api, CODECAPI_AVLowLatencyMode, out uint value));
                    Assert.AreEqual(1u, value);
                }
                Console.WriteLine($"ICodecAPI.IsSupported=0x{supported:X8}");
            }
            finally { SafeRelease(ref api); }
        }
    }

    // Passing an empty retry payload disables only the replay, leaving the native transform unchanged.
    [TestMethod, TestCategory("HardwareGpu")]
    [DataRow(false, 64, false)]
    [DataRow(true, 64, false)]
    [DataRow(false, 128, false)]
    [DataRow(true, 128, false)]
    [DataRow(false, 128, true)]
    [DataRow(true, 128, true)]
    public void NativeColdStartWithAndWithoutResubmission(bool hevc, int initialWidth, bool flush) => WithDevice(gpu =>
    {
        ReadOnlySpan<byte> payload = hevc ? NativeVideoTests.HevcBlue() : D3D11AndRdpgfxPipelineTests.H264Idr1;
        foreach (bool allowRetry in new[] { false, true })
        {
            using var decoder = new Decoder();
            Assert.IsTrue(Init(decoder, (void*)PointerValue(gpu, "_dxgiMgr"), (uint)initialWidth, 64, hevc));
            if (!allowRetry) LogTransform(decoder);
            Assert.IsTrue(hevc ? FeedHevc(decoder, payload, 0, false) : FeedAvc(decoder, payload, 0));
            Nv12GpuTexture texture = default;
            try
            {
                bool changed = false, retried = false;
                int copies = 0;
                bool flushed = false;
                List<Decoder.OutputStep> steps = [];
                for (int i = 0; i < 16; i++)
                {
                    var step = Pull(decoder, gpu.Device, gpu.Context, ref texture,
                        allowRetry ? payload : default, hevc, ref changed, ref retried);
                    steps.Add(step);
                    Assert.AreNotEqual(Decoder.OutputStep.Failed, step);
                    if (flush && changed && !flushed)
                    {
                        // Deliberately discard the queued picture after the real type change.
                        const int commandFlush = 0;
                        void* mft = (void*)PointerValue(decoder, "_mft");
                        Assert.AreEqual(S_OK, Transform_ProcessMessage(mft, commandFlush, 0));
                        Assert.AreEqual(S_OK, Transform_ProcessMessage(mft, MFT_MESSAGE_NOTIFY_START_OF_STREAM, 0));
                        flushed = true;
                    }
                    if (step == Decoder.OutputStep.Copied) copies++;
                    if (step == Decoder.OutputStep.NeedInput) break;
                }
                Console.WriteLine($"HEVC={hevc} width={initialWidth} flushed={flushed} allowRetry={allowRetry} changed={changed} retried={retried} steps={string.Join(',', steps)}");
                Assert.AreEqual(Decoder.OutputStep.NeedInput, steps[^1]);
                Assert.IsTrue(copies == 1 || (!allowRetry && changed && copies == 0));
                if (!allowRetry) Assert.IsFalse(retried);
                if (flush)
                {
                    Assert.IsTrue(flushed);
                    Assert.AreEqual(allowRetry, retried);
                    Assert.AreEqual(allowRetry ? 1 : 0, copies);
                }
            }
            finally { texture.Dispose(); }
        }
    });

    private static (byte U, byte V) ReadChroma(D3D11Backend gpu, Nv12GpuTexture texture)
    {
        Texture2D_GetDesc(texture.Texture, out var desc);
        desc.BindFlags = 0;
        desc.Usage = D3D11_USAGE_STAGING;
        desc.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
        Assert.AreEqual(S_OK, Device_CreateTexture2D(gpu.Device, in desc, out void* staging));
        try
        {
            Context_CopyResource(gpu.Context, staging, texture.Texture);
            Assert.AreEqual(S_OK, Context_Map(gpu.Context, staging, 0, D3D11_MAP_READ, 0, out var mapped));
            try
            {
                byte* uv = (byte*)mapped.pData + (desc.Height + 16) * mapped.RowPitch + 32;
                return (uv[0], uv[1]);
            }
            finally { Context_Unmap(gpu.Context, staging, 0); }
        }
        finally { SafeRelease(ref staging); }
    }

    [TestMethod, TestCategory("HardwareGpu")]
    [DataRow(true)]
    [DataRow(false)]
    public void NativeHevcProducesOneMatchingTexturePerInput(bool useWireTable) => WithDevice(gpu =>
    {
        using var decoder = new Decoder();
        void* manager = (void*)PointerValue(gpu, "_dxgiMgr");
        Assert.IsTrue(Init(decoder, manager, 64, 64, true));
        Assert.IsTrue(Read<bool>(decoder, "_hevcNalLengthSet"));
        Nv12GpuTexture texture = default;
        try
        {
            for (int i = 0; i < 12; i++)
            {
                bool red = (i & 1) != 0;
                bool skipAud = (i & 2) != 0;
                ReadOnlySpan<byte> data = red ? Red() : NativeVideoTests.HevcBlue();
                byte[] lengths = [7,0,0,0, 27,0,0,0, 43,0,0,0, 11,0,0,0, (byte)(data.Length - 88),0,0,0];
                if (skipAud) data = data[7..];
                int result = useWireTable
                    ? decoder.ProcessHevcFrame(gpu.Device, gpu.Context, ref texture, data, lengths.AsSpan(skipAud ? 4 : 0))
                    : decoder.DecodeHevcToNv12(gpu.Device, gpu.Context, manager, ref texture, 64, 64, data);
                Assert.AreEqual(1, result, $"input {i}, status={decoder.FirstFailureHResult:X8}");
                Assert.AreEqual((ulong)i + 1, Read<ulong>(decoder, "_outputCount"));
                Assert.AreEqual(((ulong)i + 1) * 166667UL, Read<ulong>(decoder, "_ptsCounter"));
                Assert.IsFalse(Read<bool>(decoder, "_hevcAudSent"));
                Assert.IsNull(Read<byte[]?>(decoder, "_pendingHevcNalLengths"));
                var (u, v) = ReadChroma(gpu, texture);
                if (i < 2) Console.WriteLine($"wire={useWireTable} input={i} U={u} V={v}");
                Assert.IsTrue(red ? v > u : u > v, $"input {i}, chroma={u},{v}");
            }
        }
        finally { texture.Dispose(); }
    });

    private struct Transform
    {
        internal void** Methods;
        internal uint Flags;
        internal int StreamError, Changes, Inputs, Outputs, LengthChecks, InfoCalls;
        internal int ChangeAt, NoSample;

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        internal static uint Release(Transform* self) => 0;

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        internal static int Message(Transform* self, int msg, nuint param) => S_OK;

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        internal static int Info(Transform* self, uint id, MFT_OUTPUT_STREAM_INFO* info)
        {
            self->InfoCalls++;
            *info = new() { dwFlags = self->Flags };
            return self->StreamError;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        internal static int TypeAt(Transform* self, uint id, uint index, void** type)
        {
            if (index != 0) return MF_E_NO_MORE_TYPES;
            int hr = MFCreateMediaType(out *type);
            if (Failed(hr)) return hr;
            hr = Attributes_SetGUID(*type, MF_MT_SUBTYPE, MFVideoFormat_NV12);
            return Failed(hr) ? hr : Attributes_SetUINT64(*type, MF_MT_FRAME_SIZE, (64UL << 32) | 64);
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        internal static int SetType(Transform* self, uint id, void* type, uint flags) => S_OK;

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        internal static int Output(Transform* self, uint flags, uint count, MFT_OUTPUT_DATA_BUFFER* data, uint* status)
        {
            self->Outputs++;
            *status = 0;
            if (self->Changes > 0 && self->Outputs >= self->ChangeAt)
            {
                self->Changes--;
                return MF_E_TRANSFORM_STREAM_CHANGE;
            }
            if (self->NoSample != 0)
            {
                data->dwStatus = 0x300;
                return S_OK;
            }
            return MF_E_TRANSFORM_NEED_MORE_INPUT;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        internal static int Input(Transform* self, uint id, void* sample, uint flags)
        {
            self->Inputs++;
            Span<byte> blob = stackalloc byte[8];
            if (Attributes_GetBlob(sample, MF_NALU_LENGTH_INFORMATION, blob, out uint n) != S_OK ||
                n != 8 || !blob.SequenceEqual(WireLengths)) return E_FAIL;

            var time = (delegate* unmanaged[Stdcall]<void*, long*, int>)(*(void***)sample)[35];
            long pts = -1;
            if (time(sample, &pts) != S_OK || pts != 1234) return E_FAIL;
            if (Sample_GetBufferByIndex(sample, 0, out void* buffer) != S_OK) return E_FAIL;
            try
            {
                uint size = 0;
                var length = (delegate* unmanaged[Stdcall]<void*, uint*, int>)(*(void***)buffer)[5];
                if (length(buffer, &size) != S_OK || size != WireData.Length) return E_FAIL;
                if (MediaBuffer_Lock(buffer, out byte* bytes) != S_OK) return E_FAIL;
                bool matches = WireData.SequenceEqual(new ReadOnlySpan<byte>(bytes, (int)size));
                if (MediaBuffer_Unlock(buffer) != S_OK || !matches) return E_FAIL;
                self->LengthChecks++;
                return self->Inputs == 1 ? MF_E_NOTACCEPTING : S_OK;
            }
            finally { SafeRelease(ref buffer); }
        }
    }

    // The zero preceding the second three-byte prefix belongs to the first entry.
    // Rescanning would instead produce 6 and 7, which the recorder rejects.
    private static ReadOnlySpan<byte> WireData => [0,0,1,0x46,1,0x50,0, 0,0,1,0x26,1,0x88];
    private static ReadOnlySpan<byte> WireLengths => [7,0,0,0, 6,0,0,0];

    private static void Bind(Decoder decoder, Transform* stub, void** slots)
    {
        slots[2] = (delegate* unmanaged[Stdcall]<Transform*, uint>)&Transform.Release;
        slots[7] = (delegate* unmanaged[Stdcall]<Transform*, uint, MFT_OUTPUT_STREAM_INFO*, int>)&Transform.Info;
        slots[14] = (delegate* unmanaged[Stdcall]<Transform*, uint, uint, void**, int>)&Transform.TypeAt;
        slots[16] = (delegate* unmanaged[Stdcall]<Transform*, uint, void*, uint, int>)&Transform.SetType;
        slots[23] = (delegate* unmanaged[Stdcall]<Transform*, int, nuint, int>)&Transform.Message;
        slots[24] = (delegate* unmanaged[Stdcall]<Transform*, uint, void*, uint, int>)&Transform.Input;
        slots[25] = (delegate* unmanaged[Stdcall]<Transform*, uint, uint, MFT_OUTPUT_DATA_BUFFER*, uint*, int>)&Transform.Output;
        stub->Methods = slots;
        SetPointer(decoder, "_mft", stub);
        Set(decoder, "_providerSuppliesSamples", true);
        Set(decoder, "_hevcNalLengthSet", true);
    }

    [TestMethod, TestCategory("HardwareGpu")]
    public void BackPressureAndFirstChangeReplayPreserveOriginalTableBytesAndTimestamp() => WithDevice(gpu =>
    {
        void** slots = stackalloc void*[26];
        Transform stub = new() { Flags = MFT_OUTPUT_STREAM_PROVIDES_SAMPLES, Changes = 1, ChangeAt = 2 };
        using var decoder = new Decoder();
        Bind(decoder, &stub, slots);
        Set(decoder, "_ptsCounter", 1234UL);
        Nv12GpuTexture target = default;
        Assert.AreEqual(-1, decoder.ProcessHevcFrame(gpu.Device, gpu.Context, ref target, WireData, [6,0,0,0]));
        Assert.AreEqual(0, stub.Inputs);
        Assert.AreEqual(0, decoder.ProcessHevcFrame(gpu.Device, gpu.Context, ref target, WireData, WireLengths));
        Assert.AreEqual(3, stub.Inputs);
        Assert.AreEqual(3, stub.LengthChecks);
        Assert.AreEqual(4, stub.Outputs);
        Assert.AreEqual(1, stub.InfoCalls);
        Assert.AreEqual(1234UL + 166667, Read<ulong>(decoder, "_ptsCounter"));
        Assert.IsNull(Read<byte[]?>(decoder, "_pendingHevcNalLengths"));
        Assert.IsNull(decoder.FirstFailureHResult);
    });

    [TestMethod, TestCategory("HardwareGpu")]
    public void StreamChangeRefreshesSampleOwnershipAndPropagatesInfoFailure() => WithDevice(gpu =>
    {
        void** slots = stackalloc void*[26];
        Transform stub = new() { Changes = 1 };
        using var decoder = new Decoder();
        Bind(decoder, &stub, slots);
        Nv12GpuTexture target = default;
        bool changed = false, retried = false;
        Decoder.OutputStep Next() => Pull(decoder, gpu.Device, gpu.Context, ref target, default, true, ref changed, ref retried);

        Assert.AreEqual(Decoder.OutputStep.Retry, Next());
        Assert.IsFalse(Read<bool>(decoder, "_providerSuppliesSamples"));
        Assert.AreEqual(Decoder.OutputStep.NeedInput, Next());
        void* sample = (void*)PointerValue(decoder, "_allocOutSample");
        Assert.IsTrue(sample != null);
        Assert.AreEqual(S_OK, Sample_GetBufferByIndex(sample, 0, out void* buffer));
        try
        {
            Assert.AreEqual(S_OK, QueryInterface(buffer, IID_IMFDXGIBuffer, out void* dxgi));
            SafeRelease(ref dxgi);
        }
        finally { SafeRelease(ref buffer); }

        stub.NoSample = 1;
        Assert.AreEqual(Decoder.OutputStep.NeedInput, Next());
        Assert.AreEqual(0UL, Read<ulong>(decoder, "_outputCount"));
        Assert.IsTrue(target.Texture == null);
        stub.NoSample = 0;
        stub.Flags = MFT_OUTPUT_STREAM_PROVIDES_SAMPLES;
        stub.Changes = 1;
        Assert.AreEqual(Decoder.OutputStep.Retry, Next());
        Assert.IsTrue(Read<bool>(decoder, "_providerSuppliesSamples"));
        Assert.AreEqual(nint.Zero, PointerValue(decoder, "_allocOutSample"));
        stub.StreamError = MF_E_DXGI_NEW_VIDEO_DEVICE;
        stub.Changes = 1;
        Assert.AreEqual(Decoder.OutputStep.Failed, Next());
        Assert.AreEqual(stub.StreamError, decoder.FirstFailureHResult);
        Assert.AreEqual(3, stub.InfoCalls);
    });
}

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using HvRDP.Graphics;
using HvRDP.Memory;
using HvRDP.Tests.GpuMemory;
using Microsoft.Win32.SafeHandles;
using static HvRDP.Graphics.D3D11ComInterop;
using static HvRDP.Tests.GpuMemory.Inspect;

namespace HvRDP.Tests.HardwareVideo;

[TestClass, DoNotParallelize]
public sealed partial class MftProbingAndAudTests : TrackResources
{
    [TestMethod]
    [DataRow("00000109", "0000016588")]
    [DataRow("00000109", "000000016588")]
    [DataRow("0000000109", "0000016588")]
    [DataRow("0000000109", "000000016588")]
    [DataRow("0000010910", "0000016588")]
    [DataRow("0000010930", "000000016588")]
    [DataRow("000000010950", "0000016588")]
    [DataRow("0000000109F0", "000000016588")]
    [DataRow("00000000010910", "00000168")]
    [DataRow("0000010910000000010910", "000001674200000168FF0000016588")]
    [DataRow("000001091000000301", "00000165880000010910")]
    public void LeadingAudPreservesEntireNextNal(string aud, string tail)
    {
        var input = Convert.FromHexString(aud + tail);
        var result = DxgiVideoMftDecoder.StripLeadingH264Aud(input);
        Assert.AreEqual(tail, Convert.ToHexString(result));
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("0000")]
    [DataRow("000001")]
    [DataRow("00000109")]
    [DataRow("0000000109")]
    [DataRow("00000189100000016588")]
    [DataRow("0000000189000000016588")]
    [DataRow("000001E910")]
    [DataRow("00000165880000010910")]
    [DataRow("00000001674200000109100000016588")]
    [DataRow("0109100000016588")]
    public void ForbiddenTruncatedOrNonLeadingHeadersAreUntouched(string input)
    {
        var bytes = Convert.FromHexString(input);
        Assert.IsTrue(DxgiVideoMftDecoder.StripLeadingH264Aud(bytes).SequenceEqual(bytes));
    }

    [TestMethod]
    [DataRow("0000010910")]
    [DataRow("0000000109F0")]
    [DataRow("0000010910000000010910")]
    [DataRow("0000010910000001")]
    [DataRow("00000001091000000001")]
    public void DelimitersWithoutAnotherNalDoNotProduceAnInput(string input) =>
        Assert.IsTrue(DxgiVideoMftDecoder.StripLeadingH264Aud(Convert.FromHexString(input)).IsEmpty);

    [TestMethod]
    public void InvalidationClearsBothCachedOutcomesAndFailuresExpire()
    {
        int calls = 0;
        var cache = new DxgiVideoMftDecoder.ProbeCache("test-probe", () => ++calls == 2);
        Assert.IsFalse(cache.Get());
        Assert.IsFalse(cache.Get());
        Assert.AreEqual(1, calls);
        cache.Invalidate();
        Assert.IsTrue(cache.Get());
        Assert.IsTrue(cache.Get());
        Assert.AreEqual(2, calls);
        cache.Invalidate();
        Assert.IsFalse(cache.Get());
        Assert.AreEqual(3, calls);

        var retry = new DxgiVideoMftDecoder.ProbeCache("test-retry",
            () => ++calls == 4 ? throw new InvalidOperationException() : true, failureTtlMs: 0);
        Assert.IsFalse(retry.Get());
        Assert.IsTrue(retry.Get());
        Assert.AreEqual(5, calls);
    }

    [TestMethod]
    public async Task TimedOutProbeKeepsOneWorkerAndInvalidationDiscardsLateSuccess()
    {
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource<Thread>(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        var cache = new DxgiVideoMftDecoder.ProbeCache("test-stalled", () =>
        {
            if (Interlocked.Increment(ref calls) != 1) return false;
            entered.SetResult(Thread.CurrentThread);
            return release.Wait(5000);
        }, timeoutMs: 100);

        var waiting = Task.Run(cache.Get);
        var worker = await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        try
        {
            Assert.IsFalse(worker.IsThreadPoolThread);
            Assert.IsTrue(worker.IsBackground);
            Assert.IsFalse(await waiting.WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.IsFalse(cache.Get());
            await WorkerReaper.RunAsync(static () => { }).WaitAsync(TimeSpan.FromSeconds(2));
            Assert.IsTrue(new DxgiVideoMftDecoder.ProbeCache("test-other", () => true).Get());
            cache.Invalidate();
            Assert.IsFalse(cache.Get());
            Assert.AreEqual(1, calls);
        }
        finally
        {
            release.Set();
            await WorkerReaper.RunAsync(() => Assert.IsTrue(worker.Join(2000))).WaitAsync(TimeSpan.FromSeconds(3));
        }

        Assert.IsFalse(cache.Get());
        Assert.AreEqual(2, calls);
    }

    [TestMethod, TestCategory("HardwareGpu")]
    public void NativeProbesCanBeInvalidatedAndReactivated()
    {
        for (int i = 0; i < 2; i++)
        {
            DxgiVideoMftDecoder.InvalidateProbeCache();
            Assert.IsTrue(DxgiVideoMftDecoder.IsH264MftAvailable());
            Assert.IsTrue(DxgiVideoMftDecoder.IsHevcMftAvailable());
        }
    }

    [LibraryImport("kernel32.dll")]
    private static partial uint GetCurrentThreadId();

    [LibraryImport("kernel32.dll")]
    private static partial SafeWaitHandle OpenThread(uint access, int inherit, uint id);

    [LibraryImport("kernel32.dll")]
    private static partial uint WaitForSingleObject(SafeWaitHandle handle, uint milliseconds);

    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "ThreadHandleCount")]
    private static extern uint ThreadHandleCount(ReceiveThreadTests? owner, SafeWaitHandle observer);

    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "ProbeMft")]
    private static extern bool ProbeMft(DxgiVideoMftDecoder? owner, bool hevc);

    [TestMethod, TestCategory("HardwareGpu")]
    public async Task RepeatedNativeActivationLeavesOnlyTheObserverThreadHandles()
    {
        var observers = new List<SafeWaitHandle>();
        var cache = new DxgiVideoMftDecoder.ProbeCache("test-activation", () =>
        {
            observers.Add(OpenThread(0x100000, 0, GetCurrentThreadId()));
            return ProbeMft(null, hevc: observers.Count % 2 == 0);
        });
        try
        {
            for (int i = 0; i < 50; i++)
            {
                cache.Invalidate();
                Assert.IsTrue(cache.Get());
            }
            Assert.HasCount(50, observers);
            await WorkerReaper.RunAsync(static () =>
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
            }).WaitAsync(TimeSpan.FromSeconds(8));

            foreach (var observer in observers)
            {
                Assert.IsFalse(observer.IsInvalid);
                Assert.AreEqual(0u, WaitForSingleObject(observer, 0));
                Assert.AreEqual(1u, ThreadHandleCount(null, observer));
            }
        }
        finally
        {
            foreach (var observer in observers) observer.Dispose();
        }
    }

    [TestMethod, TestCategory("HardwareGpu")]
    [DataRow(false, 64)]
    [DataRow(true, 64)]
    [DataRow(false, 128)]
    [DataRow(true, 128)]
    public unsafe void ColdTransformDeliversFirstPicture(bool hevc, int width)
    {
        var backend = new D3D11Backend(new object(), false, false, false);
        Nv12GpuTexture target = default;
        try
        {
            void* manager = (void*)PointerValue(backend, "_dxgiMgr");
            Assert.IsTrue(manager != null);
            for (int i = 0; i < 25; i++)
            {
                using var decoder = new DxgiVideoMftDecoder();
                int result = hevc
                    ? decoder.DecodeHevcToNv12(backend.Device, backend.Context, manager, ref target,
                        (uint)width, 64, NativeVideoTests.HevcBlue())
                    : decoder.DecodeH264ToNv12(backend.Device, backend.Context, manager, ref target,
                        (uint)width, 64, D3D11AndRdpgfxPipelineTests.H264Idr1);
                Assert.AreEqual(1, result);
                Assert.AreEqual(1UL, Read<ulong>(decoder, "_outputCount"));
                Assert.AreEqual(64u, Read<uint>(decoder, "_outWidth"));
                Assert.IsTrue(target.Texture != null);
            }
        }
        finally
        {
            target.Dispose();
            backend.ReleaseD3D11Objects();
        }
        Assert.AreEqual(0u, backend.DeviceRefsAfterRelease);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public unsafe void EarlyValidationReportsTheRequestedCodec(bool hevc)
    {
        using var decoder = new DxgiVideoMftDecoder();
        Nv12GpuTexture target = default;
        int result = hevc
            ? decoder.DecodeHevcToNv12(null, null, null, ref target, 64, 64, [])
            : decoder.DecodeH264ToNv12(null, null, null, ref target, 64, 64, []);
        Assert.AreEqual(-1, result);
        CheckFailure(decoder, hevc, null);
    }

    private static void CheckFailure(DxgiVideoMftDecoder decoder, bool hevc, int? expected)
    {
        var error = Assert.ThrowsExactly<HvRdpProtocolException>(() => decoder.CheckDecodeResult(-1));
        var failure = (DxgiVideoMftDecoder.VideoDecodeFailure)error.InnerException!;
        Assert.AreEqual(hevc ? VideoCodecMask.Hevc : VideoCodecMask.H264, failure.Codec);
        Assert.AreEqual(expected, failure.Status);
        Assert.AreEqual(expected, decoder.FirstFailureHResult);
    }

    // Only input acceptance and output ordering are scripted. Pictures are real
    // IMF samples backed by differently sized NV12 textures on the same device.
    [LibraryImport("mfplat.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static unsafe partial int MFCreateDXGISurfaceBuffer(Guid* iid, void* texture, uint index,
        int bottomUp, out void* buffer);

    private static unsafe void CreatePicture(void* device, uint width, out void* sample)
    {
        Nv12GpuTexture texture = default;
        void* buffer = null;
        try
        {
            Assert.IsTrue(texture.Ensure(device, width, 64));
            Guid iid = IID_ID3D11Texture2D;
            Assert.AreEqual(S_OK, MFCreateDXGISurfaceBuffer(&iid, texture.Texture, 0, 0, out buffer));
            Assert.AreEqual(S_OK, MFCreateSample(out sample));
            Assert.AreEqual(S_OK, Sample_AddBuffer(sample, buffer));
        }
        finally
        {
            SafeRelease(ref buffer);
            texture.Dispose();
        }
    }

    private unsafe struct Transform
    {
        internal void** Methods;
        internal int Inputs, Reads, Releases, Busy, InputError, DrainError;
        internal int TypeChanges;
        internal bool ChangeOnDrain;
        internal void* OldPicture;
        internal void* NewPicture;

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        internal static uint Release(Transform* self)
        {
            self->Releases++;
            return 0;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        internal static int StreamInfo(Transform* self, uint id, MFT_OUTPUT_STREAM_INFO* info)
        {
            *info = new() { dwFlags = MFT_OUTPUT_STREAM_PROVIDES_SAMPLES };
            return S_OK;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        internal static int AvailableType(Transform* self, uint id, uint index, void** output)
        {
            if (index != 0) return MF_E_NO_MORE_TYPES;
            int hr = MFCreateMediaType(out void* type);
            if (Failed(hr)) return hr;
            _ = Attributes_SetGUID(type, MF_MT_MAJOR_TYPE, MFMediaType_Video);
            _ = Attributes_SetGUID(type, MF_MT_SUBTYPE, MFVideoFormat_NV12);
            _ = Attributes_SetUINT64(type, MF_MT_FRAME_SIZE, (128UL << 32) | 64);
            *output = type;
            return S_OK;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        internal static int SetType(Transform* self, uint id, void* type, uint flags)
        {
            if (flags == 0) self->TypeChanges++;
            return S_OK;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        internal static int Message(Transform* self, int message, nuint value) => S_OK;

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        internal static int Input(Transform* self, uint id, void* sample, uint flags) =>
            ++self->Inputs <= self->Busy ? MF_E_NOTACCEPTING : self->InputError;

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        internal static int Output(Transform* self, uint flags, uint count, MFT_OUTPUT_DATA_BUFFER* data, uint* status)
        {
            self->Reads++;
            *status = 0;
            bool rejected = self->Inputs <= self->Busy;
            if (rejected && self->ChangeOnDrain && self->Reads == 1) return MF_E_TRANSFORM_STREAM_CHANGE;
            ref void* picture = ref (rejected ? ref self->OldPicture : ref self->NewPicture);
            if (picture == null)
                return rejected && self->DrainError != 0 ? self->DrainError : MF_E_TRANSFORM_NEED_MORE_INPUT;
            data->pSample = picture;
            picture = null;
            return S_OK;
        }
    }

    private const int DeviceRemoved = unchecked((int)0x887A0005);
    private const int InvalidData = unchecked((int)0xC00D36C4);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "set_FirstFailureHResult")]
    private static extern void SetCandidateError(DxgiVideoMftDecoder decoder, int? value);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "CompleteInitialization")]
    private static extern void CompleteInitialization(DxgiVideoMftDecoder decoder, bool configured);

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void HevcCandidateCleanupKeepsTheFirstErrorOnlyWhenAllCandidatesFail(bool configured)
    {
        using var decoder = new DxgiVideoMftDecoder();
        Set(decoder, "_activeCodec", VideoCodecMask.Hevc);
        foreach (int hr in new[] { DeviceRemoved, InvalidData })
        {
            decoder.ObserveResult(hr);
            SetCandidateError(decoder, null);
        }
        Set(decoder, "_initialized", configured);
        CompleteInitialization(decoder, configured);
        if (configured) Assert.IsNull(decoder.FirstFailureHResult);
        decoder.ObserveResult(S_OK);
        decoder.ObserveResult(E_FAIL);
        CheckFailure(decoder, true, configured ? E_FAIL : DeviceRemoved);
    }

    [TestMethod, TestCategory("HardwareGpu")]
    [DataRow(false)]
    [DataRow(true)]
    public void StreamChangeDuringDrainCannotRefeedRejectedInput(bool hevc) =>
        CheckPressure(hevc, 1, false, 0, 0, 0, 3, changeOnDrain: true);

    [TestMethod, TestCategory("HardwareGpu")]
    [DataRow(false, 1, false, 0, 0, 0, 3)]
    [DataRow(true, 2, false, 0, 0, 0, 4)]
    [DataRow(false, 2, true, 0, 0, 1, 5)]
    [DataRow(true, 1, true, 0, 0, 1, 4)]
    [DataRow(false, 3, false, 0, 0, -1, 3)]
    [DataRow(true, 3, false, 0, 0, -1, 3)]
    [DataRow(false, 1, false, InvalidData, 0, -1, 2)]
    [DataRow(true, 1, false, DeviceRemoved, 0, -1, 2)]
    [DataRow(false, 1, false, 0, DeviceRemoved, -1, 2)]
    [DataRow(true, 1, false, 0, InvalidData, -1, 2)]
    public void BackPressureNeverPublishesAnOldPictureToTheCurrentPlane(bool hevc, int busy,
        bool hasNew, int inputError, int drainError, int expected, int reads) =>
        CheckPressure(hevc, busy, hasNew, inputError, drainError, expected, reads, changeOnDrain: false);

    private static unsafe void CheckPressure(bool hevc, int busy, bool hasNew, int inputError,
        int drainError, int expected, int reads, bool changeOnDrain)
    {
        void** methods = stackalloc void*[26];
        methods[2] = (delegate* unmanaged[Stdcall]<Transform*, uint>)&Transform.Release;
        methods[7] = (delegate* unmanaged[Stdcall]<Transform*, uint, MFT_OUTPUT_STREAM_INFO*, int>)&Transform.StreamInfo;
        methods[14] = (delegate* unmanaged[Stdcall]<Transform*, uint, uint, void**, int>)&Transform.AvailableType;
        methods[16] = (delegate* unmanaged[Stdcall]<Transform*, uint, void*, uint, int>)&Transform.SetType;
        methods[23] = (delegate* unmanaged[Stdcall]<Transform*, int, nuint, int>)&Transform.Message;
        methods[24] = (delegate* unmanaged[Stdcall]<Transform*, uint, void*, uint, int>)&Transform.Input;
        methods[25] = (delegate* unmanaged[Stdcall]<Transform*, uint, uint, MFT_OUTPUT_DATA_BUFFER*, uint*, int>)&Transform.Output;
        Transform transform = new()
        {
            Methods = methods, Busy = busy, InputError = inputError, DrainError = drainError, ChangeOnDrain = changeOnDrain
        };
        var backend = new D3D11Backend(new object(), false, false, false);
        var decoder = new DxgiVideoMftDecoder();
        Nv12GpuTexture target = default;
        try
        {
            void* manager = (void*)PointerValue(backend, "_dxgiMgr");
            Assert.IsTrue(manager != null);
            SetPointer(decoder, "_mft", &transform);
            Set(decoder, "_initialized", true);
            Set(decoder, "_providerSuppliesSamples", true);
            Assert.IsTrue(target.Ensure(backend.Device, 64, 64));
            var original = target;
            if (!changeOnDrain) CreatePicture(backend.Device, 128, out transform.OldPicture);
            if (hasNew) CreatePicture(backend.Device, 96, out transform.NewPicture);

            int result = hevc
                ? decoder.DecodeHevcToNv12(backend.Device, backend.Context, manager, ref target, 64, 64, [0, 0, 1, 0x26, 1, 0x80])
                : decoder.DecodeH264ToNv12(backend.Device, backend.Context, manager, ref target, 64, 64, [0, 0, 1, 0x65, 0x88]);

            Assert.AreEqual(expected, result);
            Assert.AreEqual(drainError != 0 ? 1 : Math.Min(3, busy + 1), transform.Inputs);
            Assert.AreEqual(reads, transform.Reads);
            Assert.AreEqual(changeOnDrain ? 1 : 0, transform.TypeChanges);
            Assert.IsTrue(transform.OldPicture == null && transform.NewPicture == null);
            Assert.AreEqual(expected < 0 ? 0UL : 166667UL, Read<ulong>(decoder, "_ptsCounter"));
            Assert.AreEqual(hasNew ? 96u : 64u, target.Width);
            if (!hasNew)
                Assert.IsTrue(target.Texture == original.Texture && target.SrvY == original.SrvY && target.SrvUV == original.SrvUV);

            int failure = inputError != 0 ? inputError : drainError;
            if (failure != 0)
            {
                decoder.ObserveResult(S_OK);
                decoder.ObserveResult(E_FAIL);
            }
            if (result < 0) CheckFailure(decoder, hevc, failure != 0 ? failure : null);
            else Assert.IsNull(decoder.FirstFailureHResult);
        }
        finally
        {
            decoder.Dispose();
            SafeRelease(ref transform.OldPicture);
            SafeRelease(ref transform.NewPicture);
            target.Dispose();
            backend.ReleaseD3D11Objects();
        }
        Assert.AreEqual(1, transform.Releases);
        Assert.AreEqual(0u, backend.DeviceRefsAfterRelease);
    }
}

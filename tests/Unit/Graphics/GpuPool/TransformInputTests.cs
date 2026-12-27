using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using HvRDP.Graphics;
using static HvRDP.Graphics.D3D11ComInterop;
using static HvRDP.Tests.GpuMemory.Inspect;

namespace HvRDP.Tests.GpuMemory;

[TestClass, DoNotParallelize, TestCategory("HardwareGpu")]
public sealed unsafe class TransformInputTests : TrackResources
{
    private const int NotAccepting = unchecked((int)0xC00D36B5);
    private const string TrailingAud = "00000001460150";

    // Interpose only at the transform boundary. The samples and their media
    // buffers are built by DxgiVideoMftDecoder and allocated by mfplat.
    private struct Recorder
    {
        internal void** Methods;
        internal int Inputs, Reads, Busy, Failure, Releases, EndMessages;
        internal fixed int Length[4];
        internal fixed byte Bytes[1024];

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        internal static uint Release(Recorder* self)
        {
            self->Releases++;
            return 0;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        internal static int Message(Recorder* self, int message, nuint value)
        {
            if (message == MFT_MESSAGE_NOTIFY_END_OF_STREAM) self->EndMessages++;
            return S_OK;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        internal static int Input(Recorder* self, uint id, void* sample, uint flags)
        {
            int index = self->Inputs++;
            if (index >= 4 || id != 0 || flags != 0 || sample == null) return E_FAIL;
            if (Sample_GetBufferByIndex(sample, 0, out void* buffer) != S_OK) return E_FAIL;
            try
            {
                uint size = 0;
                var getLength = (delegate* unmanaged[Stdcall]<void*, uint*, int>)(*(void***)buffer)[5];
                if (getLength(buffer, &size) != S_OK || size > 256) return E_FAIL;
                if (MediaBuffer_Lock(buffer, out byte* p) != S_OK) return E_FAIL;
                self->Length[index] = (int)size;
                Buffer.MemoryCopy(p, self->Bytes + index * 256, 256, size);
                if (MediaBuffer_Unlock(buffer) != S_OK) return E_FAIL;
                return index < self->Busy ? NotAccepting : self->Failure;
            }
            finally
            {
                SafeRelease(ref buffer);
            }
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        internal static int Output(Recorder* self, uint flags, uint count, MFT_OUTPUT_DATA_BUFFER* data, uint* status)
        {
            self->Reads++;
            *status = 0;
            return MF_E_TRANSFORM_NEED_MORE_INPUT;
        }
    }

    private sealed class Probe : IDisposable
    {
        internal readonly DxgiVideoMftDecoder Decoder = new();
        private readonly D3D11Backend _backend = new(new object(), false, false, false);
        private Nv12GpuTexture _target;
        private Recorder* _recorder;

        internal Probe()
        {
            if (PointerValue(_backend, "_dxgiMgr") == 0)
            {
                _backend.ReleaseD3D11Objects();
                Assert.Fail("A working D3D11 DXGI device manager is required.");
            }
            _recorder = (Recorder*)NativeMemory.AllocZeroed((nuint)sizeof(Recorder));
            void** methods = (void**)NativeMemory.AllocZeroed(26, (nuint)sizeof(void*));
            _recorder->Methods = methods;
            methods[2] = (delegate* unmanaged[Stdcall]<Recorder*, uint>)&Recorder.Release;
            methods[23] = (delegate* unmanaged[Stdcall]<Recorder*, int, nuint, int>)&Recorder.Message;
            methods[24] = (delegate* unmanaged[Stdcall]<Recorder*, uint, void*, uint, int>)&Recorder.Input;
            methods[25] = (delegate* unmanaged[Stdcall]<Recorder*, uint, uint, MFT_OUTPUT_DATA_BUFFER*, uint*, int>)&Recorder.Output;
            SetPointer(Decoder, "_mft", _recorder);
            Set(Decoder, "_initialized", true);
            Set(Decoder, "_providerSuppliesSamples", true);
        }

        internal int Inputs => _recorder->Inputs;
        internal int Reads => _recorder->Reads;
        internal int Busy { set => _recorder->Busy = value; }
        internal int Failure { set => _recorder->Failure = value; }

        internal string Sample(int index)
        {
            Assert.IsLessThan(Inputs, index);
            return Convert.ToHexString(new ReadOnlySpan<byte>(_recorder->Bytes + 256 * index, _recorder->Length[index]));
        }

        internal int Feed(string hex, bool hevc = true)
        {
            void* manager = (void*)PointerValue(_backend, "_dxgiMgr");
            var data = Convert.FromHexString(hex);
            return hevc
                ? Decoder.DecodeHevcToNv12(_backend.Device, _backend.Context, manager, ref _target, 64, 64, data)
                : Decoder.DecodeH264ToNv12(_backend.Device, _backend.Context, manager, ref _target, 64, 64, data);
        }

        public void Dispose()
        {
            if (_recorder == null) return;
            bool active = PointerValue(Decoder, "_mft") != 0;
            Decoder.Dispose();
            Decoder.Dispose();
            _target.Dispose();
            _backend.ReleaseD3D11Objects();
            int released = _recorder->Releases, ended = _recorder->EndMessages;
            NativeMemory.Free(_recorder->Methods);
            NativeMemory.Free(_recorder);
            _recorder = null;
            Assert.AreEqual(1, released);
            Assert.AreEqual(active ? 1 : 0, ended);
            Assert.AreEqual(0u, _backend.DeviceRefsAfterRelease);
        }
    }

    [TestMethod]
    [DataRow("00000001460110", "000001260188")]
    [DataRow("000001460150", "00000001420101")]
    [DataRow("", "00000140010C")]
    [DataRow("", "0000014601")]
    [DataRow("", "000000014601")]
    public void HevcAppendsOneDelimiterAndOnlyRemovesCompleteLeadingAudAfterFirstSample(string aud, string nal)
    {
        using var probe = new Probe();
        Assert.AreEqual(0, probe.Feed(aud + nal));
        Assert.AreEqual(0, probe.Feed(aud + nal));
        Assert.AreEqual(2, probe.Inputs);
        Assert.AreEqual(aud + nal + TrailingAud, probe.Sample(0));
        Assert.AreEqual(nal + TrailingAud, probe.Sample(1));
        Assert.AreEqual(333334UL, Read<ulong>(probe.Decoder, "_ptsCounter"));
        Assert.IsNull(probe.Decoder.FirstFailureHResult);
    }

    [TestMethod]
    [DataRow(false, "0000010910")]
    [DataRow(false, "0000000109F0")]
    [DataRow(true, "000001460110")]
    [DataRow(true, "00000001460150")]
    public void LoneAudNeverConsumesSampleTime(bool hevc, string aud)
    {
        using var probe = new Probe();
        Assert.AreEqual(0, probe.Feed(aud, hevc));
        Assert.AreEqual(0, probe.Inputs);
        Assert.AreEqual(0, probe.Reads);
        Assert.AreEqual(0UL, Read<ulong>(probe.Decoder, "_ptsCounter"));
        Assert.IsFalse(Read<bool>(probe.Decoder, "_hevcAudSent"));
    }

    [TestMethod]
    [DataRow("0000010910000000016742C0", "000000016742C0")]
    [DataRow("0000000109F000000165AB", "00000165AB")]
    [DataRow("000000010910FF00000168", "00000168")]
    [DataRow("00000109", "00000109")]
    [DataRow("000001670000030109", "000001670000030109")]
    public void AvcSampleRetainsExactBytesAfterOptionalDelimiter(string input, string expected)
    {
        using var probe = new Probe();
        Assert.AreEqual(0, probe.Feed(input, false));
        Assert.AreEqual(expected, probe.Sample(0));
        Assert.AreEqual(1, probe.Reads);
    }

    [TestMethod]
    [DataRow(1, true)]
    [DataRow(2, true)]
    [DataRow(3, true)]
    [DataRow(2, false)]
    [DataRow(3, false)]
    public void BackPressureRetriesSamePayloadAtMostTwice(int busy, bool hevc)
    {
        using var probe = new Probe { Busy = busy };
        string input = hevc ? "000001460110000001260180" : "0000016580";
        bool failed = busy == 3;
        Assert.AreEqual(failed ? -1 : 0, probe.Feed(input, hevc));
        Assert.AreEqual(Math.Min(3, busy + 1), probe.Inputs);
        Assert.AreEqual(failed ? 2 : busy + 1, probe.Reads);
        for (int i = 0; i < probe.Inputs; i++)
            Assert.AreEqual(input + (hevc ? TrailingAud : ""), probe.Sample(i));
        Assert.AreEqual(failed ? 0UL : 166667UL, Read<ulong>(probe.Decoder, "_ptsCounter"));
        Assert.IsNull(probe.Decoder.FirstFailureHResult);
        Assert.AreEqual(failed, Read<bool>(probe.Decoder, "_failed"));
        if (failed)
        {
            Assert.AreEqual(-1, probe.Feed(input, hevc));
            Assert.AreEqual(3, probe.Inputs);
        }
    }

    private struct OutputSequence(int copies, int retries, bool fails) : DxgiVideoMftDecoder.IOutputSource
    {
        internal int Calls;

        public DxgiVideoMftDecoder.OutputStep Read()
        {
            Calls++;
            if (Calls <= copies) return DxgiVideoMftDecoder.OutputStep.Copied;
            if (Calls <= copies + retries) return DxgiVideoMftDecoder.OutputStep.Retry;
            return fails ? DxgiVideoMftDecoder.OutputStep.Failed : DxgiVideoMftDecoder.OutputStep.NeedInput;
        }
    }

    [TestMethod]
    [DataRow(0, 0, false, 0, 1)]
    [DataRow(2, 0, false, 1, 3)]
    [DataRow(1, 1, true, -1, 3)]
    [DataRow(64, 0, false, 1, 65)]
    [DataRow(65, 0, false, -1, 65)]
    [DataRow(64, 7, false, 1, 72)]
    [DataRow(64, 8, false, -1, 72)]
    [DataRow(0, 71, false, 0, 72)]
    [DataRow(0, 72, false, -1, 72)]
    public void DrainSeparatesPictureLimitFromTotalAttemptLimit(int copies, int retries, bool fails,
        int expected, int reads)
    {
        var source = new OutputSequence(copies, retries, fails);
        Assert.AreEqual(expected, DxgiVideoMftDecoder.Drain(ref source));
        Assert.AreEqual(reads, source.Calls);
    }

    [TestMethod]
    [DataRow(unchecked((int)0x887A0005))]
    [DataRow(unchecked((int)0x887A0007))]
    [DataRow(unchecked((int)0xC00D36C4))]
    public void FatalSubmitPreservesOriginalStatusThroughDecoderTeardown(int status)
    {
        using var probe = new Probe { Failure = status };
        int result = probe.Feed("000001420101");
        Assert.AreEqual(-1, result);
        Assert.AreEqual(0, probe.Reads);
        Assert.AreEqual(status, probe.Decoder.FirstFailureHResult);
        probe.Decoder.ObserveResult(E_FAIL);
        var error = Assert.ThrowsExactly<HvRdpProtocolException>(() => probe.Decoder.CheckDecodeResult(result));
        Assert.AreEqual(status, ((DxgiVideoMftDecoder.VideoDecodeFailure)error.InnerException!).Status);
        Assert.AreEqual(nint.Zero, PointerValue(probe.Decoder, "_mft"));
        Assert.IsFalse(Read<bool>(probe.Decoder, "_hevcAudSent"));
    }
}

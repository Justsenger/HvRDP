using static HvRDP.Graphics.D3D11ComInterop;

namespace HvRDP.Graphics;

/// <summary>
/// Hardware-accelerated zero-copy Media Foundation DXGI MFT decoder for H.264 (<c>AVC420</c>/<c>AVC444</c>)
/// and H.265 (<c>HEVC420</c>) with strict 0-frame buffering lag and isolated background COM probing.
/// </summary>
internal sealed unsafe partial class DxgiVideoMftDecoder : IDisposable
{
    private static readonly object s_probeGate = new();
    private static int s_h264Probed; // 0 = unknown, 1 = yes, -1 = no
    private static int s_hevcProbed; // 0 = unknown, 1 = yes, -1 = no

    private static ReadOnlySpan<byte> HevcTrailingAud => [0x00, 0x00, 0x00, 0x01, 0x46, 0x01, 0x50];

    private void* _mft;
    private void* _allocOutSample;
    private bool _initialized;
    private bool _failed;
    internal int? FirstFailureHResult { get; private set; }

    internal int ObserveResult(int result)
    {
        if (Failed(result)) FirstFailureHResult ??= result;
        return result;
    }

    internal void CheckDecodeResult(int result)
    {
        if (result >= 0) return; // Zero requests more input without invalidating the decoder.
        FailAndRelease();
        var failure = new VideoDecodeFailure(FirstFailureHResult, _activeCodec);
        throw new HvRdpProtocolException(HvRdpErrorCode.CodecError, failure.Message, failure);
    }

    internal sealed class VideoDecodeFailure(int? status, VideoCodecMask codec = VideoCodecMask.All) : Exception(status.HasValue
        ? $"Video decode failed (HRESULT 0x{status.Value:X8})."
        : "Video decode failed without a native status.")
    {
        internal int? Status { get; } = status;
        internal VideoCodecMask Codec { get; } = codec;
    }
    private VideoCodecMask _activeCodec;
    private bool _providerSuppliesSamples;
    private bool _hevcAudSent;
    private uint _outWidth;
    private uint _outHeight;
    private ulong _ptsCounter;
    private ulong _outputCount;

    /// <summary>
    /// Probes <c>CMSH264DecoderMFT</c> availability on an isolated background MTA thread
    /// so the caller thread's STA/MTA/uninitialized COM apartment is never mutated.
    /// </summary>
    public static bool IsH264MftAvailable()
    {
        int cached = Volatile.Read(ref s_h264Probed);
        if (cached != 0)
            return cached > 0;

        lock (s_probeGate)
        {
            if (s_h264Probed != 0)
                return s_h264Probed > 0;

            bool ok = false;
            if (IsMediaFoundationLoaded)
            {
                var probeThread = new Thread(() =>
                {
                    int coHr = CoInitializeEx(COINIT_MULTITHREADED);
                    bool didCo = coHr is S_OK or S_FALSE;
                    bool didMf = Succeeded(MFStartup());
                    if (didMf)
                    {
                        if (Succeeded(CoCreateInstance(CLSID_CMSH264DecoderMFT, CLSCTX_INPROC_SERVER, IID_IMFTransform, out void* mft)) && mft != null)
                        {
                            ok = true;
                            SafeRelease(ref mft);
                        }
                        _ = MFShutdown();
                    }
                    if (didCo)
                        CoUninitialize();
                })
                {
                    IsBackground = true,
                    Name = "HvRDP-H264Probe",
                };
                probeThread.Start();
                probeThread.Join();
            }

            Volatile.Write(ref s_h264Probed, ok ? 1 : -1);
            return ok;
        }
    }

    /// <summary>
    /// Probes HEVC video decoder MFT availability on an isolated background MTA thread
    /// so the caller thread's STA/MTA/uninitialized COM apartment is never mutated.
    /// </summary>
    public static bool IsHevcMftAvailable()
    {
        int cached = Volatile.Read(ref s_hevcProbed);
        if (cached != 0)
            return cached > 0;

        lock (s_probeGate)
        {
            if (s_hevcProbed != 0)
                return s_hevcProbed > 0;

            bool ok = false;
            if (HasMftEnumEx)
            {
                var probeThread = new Thread(() =>
                {
                    int coHr = CoInitializeEx(COINIT_MULTITHREADED);
                    bool didCo = coHr is S_OK or S_FALSE;
                    bool didMf = Succeeded(MFStartup());
                    if (didMf)
                    {
                        void* mft = ActivateHevcDecoderMft();
                        if (mft != null)
                        {
                            ok = true;
                            SafeRelease(ref mft);
                        }
                        _ = MFShutdown();
                    }
                    if (didCo)
                        CoUninitialize();
                })
                {
                    IsBackground = true,
                    Name = "HvRDP-HEVCProbe",
                };
                probeThread.Start();
                probeThread.Join();
            }

            Volatile.Write(ref s_hevcProbed, ok ? 1 : -1);
            return ok;
        }
    }

    /// <summary>
    /// Decodes an H.264 Annex-B frame directly into <paramref name="dstTex"/> on the GPU.
    /// Returns <c>1</c> if a decoded frame was copied, <c>0</c> if more input is needed, or <c>-1</c> on fatal error.
    /// </summary>
    public int DecodeH264ToNv12(
        void* d3dDevice,
        void* d3dContext,
        void* dxgiManager,
        ref Nv12GpuTexture dstTex,
        uint surfWidth,
        uint surfHeight,
        ReadOnlySpan<byte> annexB)
    {
        if (annexB.IsEmpty || d3dDevice == null || d3dContext == null || dxgiManager == null)
            return -1;

        _activeCodec = VideoCodecMask.H264;
        ReadOnlySpan<byte> stripped = StripLeadingH264Aud(annexB);
        if (stripped.IsEmpty) return 0;
        if (!_initialized && !_failed)
        {
            if (!InitDxgiMft(dxgiManager, surfWidth, surfHeight, isHevc: false))
                _failed = true;
        }

        if (_mft == null || _failed)
            return -1;

        return ProcessFrame(d3dDevice, d3dContext, ref dstTex, stripped, false);
    }

    /// <summary>
    /// Decodes an H.265/HEVC Annex-B frame directly into <paramref name="dstTex"/> on the GPU with strict 0-frame lag.
    /// Returns <c>1</c> if a decoded frame was copied, <c>0</c> if more input is needed, or <c>-1</c> on fatal error.
    /// </summary>
    public int DecodeHevcToNv12(
        void* d3dDevice,
        void* d3dContext,
        void* dxgiManager,
        ref Nv12GpuTexture dstTex,
        uint surfWidth,
        uint surfHeight,
        ReadOnlySpan<byte> annexB,
        ReadOnlySpan<byte> nalLengths = default)
    {
        if (annexB.IsEmpty || d3dDevice == null || d3dContext == null || dxgiManager == null)
            return -1;
        _activeCodec = VideoCodecMask.Hevc;
        _ = nalLengths;
        if (GetLeadingHevcAudLength(annexB) == annexB.Length) return 0;
        if (!_initialized && !_failed)
        {
            if (!InitDxgiMft(dxgiManager, surfWidth, surfHeight, isHevc: true))
                _failed = true;
        }

        if (_mft == null || _failed)
            return -1;

        return ProcessFrame(d3dDevice, d3dContext, ref dstTex, annexB, true);
    }

    private const int NotAccepting = unchecked((int)0xC00D36B5);
    private bool _backPressure;

    internal enum OutputStep { NeedInput, Copied, Retry, Failed }
    internal interface IOutputSource { OutputStep Read(); }

    // A transform may release several delayed pictures after accepting a single sample.
    // The surface must contain the last one when we return to the compositor.
    internal static int Drain<T>(ref T source) where T : IOutputSource, allows ref struct
    {
        int copied = 0;
        for (int attempt = 0; attempt < 72; attempt++)
        {
            switch (source.Read())
            {
                case OutputStep.NeedInput: return copied == 0 ? 0 : 1;
                case OutputStep.Copied:
                    if (++copied > 64) return -1;
                    break;
                case OutputStep.Retry: break;
                default: return -1;
            }
        }
        return -1;
    }

    internal static bool CanRetry(int hr, int attempts) => hr == NotAccepting && attempts < 2;

    private bool Submit(void* sample)
    {
        int status = Transform_ProcessInput(_mft, 0, sample, 0);
        _backPressure = status == NotAccepting;
        return !_backPressure && Succeeded(ObserveResult(status));
    }

    private int ProcessFrame(void* device, void* context, ref Nv12GpuTexture target,
        ReadOnlySpan<byte> data, bool hevc)
    {
        int produced = 0;
        for (int attempt = 0; ; attempt++)
        {
            _backPressure = false;
            bool accepted = hevc ? FeedHevcSample(data, _ptsCounter) : FeedH264Sample(data, _ptsCounter);
            if (accepted)
            {
                _ptsCounter += 166667;
                int last = DrainDecodedOutput(device, context, ref target, data, hevc);
                return last < 0 ? -1 : Math.Max(produced, last);
            }
            if (!CanRetry(_backPressure ? NotAccepting : E_FAIL, attempt))
            {
                FailAndRelease();
                return -1;
            }
            int drained = DrainDecodedOutput(device, context, ref target, default, hevc);
            if (drained < 0) return -1;
            produced |= drained;
        }
    }

    /// <summary>
    /// Strips optional leading H.264 Access Unit Delimiter (<c>00 00 01 09 xx</c> or <c>00 00 00 01 09 xx</c>)
    /// so Windows <c>CMSH264DecoderMFT</c> in DXGI mode outputs every frame immediately with 0-frame lag.
    /// </summary>
    internal static ReadOnlySpan<byte> StripLeadingH264Aud(ReadOnlySpan<byte> annexB)
    {
        if (annexB.Length >= 6 &&
            annexB[0] == 0 && annexB[1] == 0 && annexB[2] == 0 && annexB[3] == 1 &&
            (annexB[4] & 0x1F) == 9)
        {
            for (int i = 6; i + 3 < annexB.Length; i++)
            {
                if (annexB[i] == 0 && annexB[i + 1] == 0 &&
                    (annexB[i + 2] == 1 || (annexB[i + 2] == 0 && annexB[i + 3] == 1)))
                {
                    return annexB[i..];
                }
            }
            return [];
        }
        else if (annexB.Length >= 5 &&
                 annexB[0] == 0 && annexB[1] == 0 && annexB[2] == 1 &&
                 (annexB[3] & 0x1F) == 9)
        {
            for (int i = 5; i + 3 < annexB.Length; i++)
            {
                if (annexB[i] == 0 && annexB[i + 1] == 0 &&
                    (annexB[i + 2] == 1 || (annexB[i + 2] == 0 && annexB[i + 3] == 1)))
                {
                    return annexB[i..];
                }
            }
            return [];
        }

        return annexB;
    }

    internal static int GetLeadingHevcAudLength(ReadOnlySpan<byte> annexB)
    {
        int sc = 0;
        if (annexB.Length >= 4 && annexB[0] == 0 && annexB[1] == 0 && annexB[2] == 0 && annexB[3] == 1)
            sc = 4;
        else if (annexB.Length >= 3 && annexB[0] == 0 && annexB[1] == 0 && annexB[2] == 1)
            sc = 3;

        if (sc == 0 || annexB.Length < sc + 3 || (((annexB[sc] >> 1) & 0x3F) != 35))
            return 0;

        return sc + 3;
    }

    private void FailAndRelease()
    {
        _failed = true;
        SafeRelease(ref _allocOutSample);
        SafeRelease(ref _mft);
    }

    public void Dispose()
    {
        SafeRelease(ref _allocOutSample);
        if (_mft != null)
        {
            _ = Transform_ProcessMessage(_mft, MFT_MESSAGE_NOTIFY_END_OF_STREAM, 0);
            SafeRelease(ref _mft);
        }
        _initialized = false;
    }
}

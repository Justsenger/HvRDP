using HvRDP.Memory;
using static HvRDP.Graphics.D3D11ComInterop;

namespace HvRDP.Graphics;

/// <summary>
/// Hardware-accelerated zero-copy Media Foundation DXGI MFT decoder for H.264 (<c>AVC420</c>/<c>AVC444</c>)
/// and H.265 (<c>HEVC420</c>) with isolated background COM probing.
/// </summary>
internal sealed unsafe partial class DxgiVideoMftDecoder : IDisposable
{
    private static readonly ProbeCache s_h264Probe = new("HvRDP-H264Probe", static () => ProbeMft(false));
    private static readonly ProbeCache s_hevcProbe = new("HvRDP-HEVCProbe", static () => ProbeMft(true));

    private static ReadOnlySpan<byte> HevcTrailingAud => [0x00, 0x00, 0x00, 0x01, 0x46, 0x01, 0x50];

    private void* _mft;
    private void* _allocOutSample;
    private bool _initialized;
    private bool _failed;
    private int? _firstSetupFailure;
    internal int? FirstFailureHResult { get; private set; }

    internal int ObserveResult(int result)
    {
        if (Failed(result))
        {
            FirstFailureHResult ??= result;
            if (!_initialized) _firstSetupFailure ??= result;
        }
        return result;
    }

    private void CompleteInitialization(bool configured)
    {
        // HEVC enumeration clears candidate-local errors before trying the next
        // transform. Restore the first observed failure only if none worked.
        if (!configured)
        {
            _failed = true;
            FirstFailureHResult = _firstSetupFailure ?? FirstFailureHResult;
        }
        _firstSetupFailure = null;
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

    public static bool IsH264MftAvailable() => s_h264Probe.Get();
    public static bool IsHevcMftAvailable() => s_hevcProbe.Get();

    internal static void InvalidateProbeCache()
    {
        s_h264Probe.Invalidate();
        s_hevcProbe.Invalidate();
    }

    // One background MTA per outstanding activation. Callers share its deadline, even
    // if the native call stalls. Never queue a wait for a stalled MFT on the reaper.
    internal sealed class ProbeCache(string name, Func<bool> probe, int timeoutMs = 3000, int failureTtlMs = 5000)
    {
        private readonly object _gate = new();
        private TaskCompletionSource<bool>? _pending;
        private long _deadline, _retryAfter;
        private bool _available;

        internal bool Get()
        {
            if (Volatile.Read(ref _available)) return true;

            Task<bool> result;
            long deadline;
            bool start = false;
            lock (_gate)
            {
                if (_available) return true;
                long now = Environment.TickCount64;
                if (now < _retryAfter) return false;
                if (_pending is null)
                {
                    start = true;
                    _deadline = now + timeoutMs;
                    _pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
                }
                deadline = _deadline;
                result = _pending.Task;
            }

            if (start)
            {
                try
                {
                    new Thread(Run) { IsBackground = true, Name = name }.UnsafeStart();
                }
                catch (Exception error) when (error is ThreadStartException or OutOfMemoryException)
                {
                    Complete(false);
                }
            }

            long remaining = deadline - Environment.TickCount64;
            if (!result.IsCompleted && (remaining <= 0 || !result.Wait((int)remaining))) return false;
            return result.Result;
        }

        internal void Invalidate()
        {
            lock (_gate)
            {
                Volatile.Write(ref _available, false);
                _retryAfter = 0;
                // Release waiters, but keep the slot until the old worker leaves COM.
                _pending?.TrySetResult(false);
            }
        }

        private void Run()
        {
            bool available = false;
            try { available = probe(); }
            catch (Exception) { /* A failed activation is retryable. */ }
            finally
            {
                var worker = Thread.CurrentThread;
                WorkerReaper.Post(() => worker.Join(1000));
                Complete(available);
            }
        }

        private void Complete(bool available)
        {
            lock (_gate)
            {
                if (_pending!.TrySetResult(available))
                {
                    Volatile.Write(ref _available, available);
                    if (!available) _retryAfter = Environment.TickCount64 + failureTtlMs;
                }
                _pending = null;
            }
        }
    }

    private static bool ProbeMft(bool hevc)
    {
        if (hevc ? !HasMftEnumEx : !IsMediaFoundationLoaded) return false;
        if (CoInitializeEx(COINIT_MULTITHREADED) is not (S_OK or S_FALSE)) return false;
        try
        {
            if (Failed(MFStartup())) return false;
            void* mft = null;
            try
            {
                if (hevc) mft = ActivateHevcDecoderMft();
                else if (Failed(CoCreateInstance(CLSID_CMSH264DecoderMFT, CLSCTX_INPROC_SERVER,
                    IID_IMFTransform, out mft))) return false;
                return mft != null;
            }
            finally
            {
                SafeRelease(ref mft);
                _ = MFShutdown();
            }
        }
        finally
        {
            CoUninitialize();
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
        _activeCodec = VideoCodecMask.H264;
        if (annexB.IsEmpty || d3dDevice == null || d3dContext == null || dxgiManager == null)
            return -1;

        ReadOnlySpan<byte> stripped = StripLeadingH264Aud(annexB);
        if (stripped.IsEmpty) return 0;
        if (!_initialized && !_failed)
            CompleteInitialization(InitDxgiMft(dxgiManager, surfWidth, surfHeight, isHevc: false));

        if (_mft == null || _failed)
            return -1;

        return ProcessFrame(d3dDevice, d3dContext, ref dstTex, stripped, false);
    }

    /// <summary>
    /// Decodes an H.265/HEVC Annex-B frame directly into <paramref name="dstTex"/> on the GPU.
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
        _activeCodec = VideoCodecMask.Hevc;
        if (annexB.IsEmpty || d3dDevice == null || d3dContext == null || dxgiManager == null)
            return -1;

        _ = nalLengths;
        if (GetLeadingHevcAudLength(annexB) == annexB.Length) return 0;
        if (!_initialized && !_failed)
            CompleteInitialization(InitDxgiMft(dxgiManager, surfWidth, surfHeight, isHevc: true));

        if (_mft == null || _failed)
            return -1;

        return ProcessFrame(d3dDevice, d3dContext, ref dstTex, annexB, true);
    }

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

    internal static bool CanRetry(int hr, int attempts) => hr == MF_E_NOTACCEPTING && attempts < 2;

    private bool Submit(void* sample)
    {
        int status = Transform_ProcessInput(_mft, 0, sample, 0);
        _backPressure = status == MF_E_NOTACCEPTING;
        return !_backPressure && Succeeded(ObserveResult(status));
    }

    private int ProcessFrame(void* device, void* context, ref Nv12GpuTexture target,
        ReadOnlySpan<byte> data, bool hevc)
    {
        for (int attempt = 0; ; attempt++)
        {
            _backPressure = false;
            bool accepted = hevc ? FeedHevcSample(data, _ptsCounter) : FeedH264Sample(data, _ptsCounter);
            if (accepted)
            {
                _ptsCounter += 166667;
                return DrainDecodedOutput(device, context, ref target, data, hevc);
            }
            if (!CanRetry(_backPressure ? MF_E_NOTACCEPTING : E_FAIL, attempt))
            {
                FailAndRelease();
                return -1;
            }
            if (!DrainBackPressure(device, context, hevc)) return -1;
        }
    }

    // The rejected input may target the other AVC444 plane. Consume old pictures
    // through the same stream-change path, without its payload or destination.
    private bool DrainBackPressure(void* device, void* context, bool hevc)
    {
        Nv12GpuTexture discarded = default;
        try
        {
            return DrainDecodedOutput(device, context, ref discarded, default, hevc) >= 0;
        }
        finally
        {
            discarded.Dispose();
        }
    }

    internal static ReadOnlySpan<byte> StripLeadingH264Aud(ReadOnlySpan<byte> annexB)
    {
        ReadOnlySpan<byte> startCode = [0, 0, 1];
        while (true)
        {
            // Preserve an incomplete header-only prefix for the caller.
            int prefixEnd = annexB.IndexOfAnyExcept((byte)0);
            if (prefixEnd < 2 || prefixEnd > annexB.Length - 3 || annexB[prefixEnd] != 1)
                return annexB;

            byte header = annexB[prefixEnd + 1];
            if ((header & 0x80) != 0 || (header & 0x1F) != 9)
                return annexB;

            // A truncated AUD can end immediately after its header. Scan from
            // there so the first zero of the next start code is never skipped.
            var tail = annexB[(prefixEnd + 2)..];
            int next = tail.IndexOf(startCode);
            if (next < 0 || next == tail.Length - startCode.Length) return [];
            if (next > 0 && tail[next - 1] == 0) next--;
            annexB = tail[next..];
        }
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

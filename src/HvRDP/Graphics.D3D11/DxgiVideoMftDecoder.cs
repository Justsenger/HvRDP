using static HvRDP.Graphics.D3D11.D3D11ComInterop;

namespace HvRDP.Graphics.D3D11;

internal unsafe struct Nv12GpuTexture
{
    public void* Texture;
    public void* SrvY;
    public void* SrvUV;
    public uint Width;
    public uint Height;

    public bool Ensure(void* d3dDevice, uint width, uint height)
    {
        if (Texture != null && Width == width && Height == height)
            return true;

        Dispose();

        D3D11_TEXTURE2D_DESC td = new()
        {
            Width = width,
            Height = height,
            MipLevels = 1,
            ArraySize = 1,
            Format = DXGI_FORMAT_NV12,
            SampleDesc = new DXGI_SAMPLE_DESC { Count = 1, Quality = 0 },
            Usage = D3D11_USAGE_DEFAULT,
            BindFlags = D3D11_BIND_SHADER_RESOURCE,
            CPUAccessFlags = 0,
            MiscFlags = 0,
        };

        if (Failed(Device_CreateTexture2D(d3dDevice, in td, out Texture)) || Texture == null)
            return false;

        D3D11_SHADER_RESOURCE_VIEW_DESC srvDesc = new()
        {
            Format = DXGI_FORMAT_R8_UNORM,
            ViewDimension = D3D11_SRV_DIMENSION_TEXTURE2D,
            Texture2D = new D3D11_TEX2D_SRV { MostDetailedMip = 0, MipLevels = 1 },
        };

        if (Failed(Device_CreateShaderResourceView(d3dDevice, Texture, &srvDesc, out SrvY)) || SrvY == null)
        {
            Dispose();
            return false;
        }

        srvDesc.Format = DXGI_FORMAT_R8G8_UNORM;
        if (Failed(Device_CreateShaderResourceView(d3dDevice, Texture, &srvDesc, out SrvUV)) || SrvUV == null)
        {
            Dispose();
            return false;
        }

        Width = width;
        Height = height;
        return true;
    }

    public void Dispose()
    {
        SafeRelease(ref SrvUV);
        SafeRelease(ref SrvY);
        SafeRelease(ref Texture);
        Width = 0;
        Height = 0;
    }
}

/// <summary>
/// Hardware-accelerated zero-copy Media Foundation DXGI MFT decoder for H.264 (<c>AVC420</c>/<c>AVC444</c>)
/// and H.265 (<c>HEVC420</c>) with strict 0-frame buffering lag and isolated background COM probing.
/// </summary>
internal sealed unsafe class DxgiVideoMftDecoder : IDisposable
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
        var failure = new VideoDecodeFailure(FirstFailureHResult);
        throw new HvRdpProtocolException(HvRdpErrorCode.CodecError, failure.Message, failure);
    }

    internal sealed class VideoDecodeFailure(int? status) : Exception(status.HasValue
        ? $"Video decode failed (HRESULT 0x{status.Value:X8})."
        : "Video decode failed without a native status.")
    {
        internal int? Status { get; } = status;
    }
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
        ReadOnlySpan<byte> annexB)
    {
        if (annexB.IsEmpty || d3dDevice == null || d3dContext == null || dxgiManager == null)
            return -1;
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

    private bool InitDxgiMft(void* dxgiManager, uint surfW, uint surfH, bool isHevc)
    {
        if (!IsMediaFoundationLoaded || dxgiManager == null)
            return false;

        if (isHevc) return ActivateHevcDecoderMft(this, dxgiManager, surfW, surfH) != null;
        if (Failed(ObserveResult(CoCreateInstance(CLSID_CMSH264DecoderMFT, CLSCTX_INPROC_SERVER,
                IID_IMFTransform, out void* mft))) || mft == null) return false;
        return ConfigureMft(mft, dxgiManager, surfW, surfH, false);
    }

    private bool ConfigureMft(void* mft, void* dxgiManager, uint surfW, uint surfH, bool isHevc)
    {
        // Set CODECAPI_AVLowLatencyMode = 1 via both IMFAttributes (required for HEVCVideoExtension)
        // and ICodecAPI BEFORE MFT_MESSAGE_SET_D3D_MANAGER.
        if (Succeeded(Transform_GetAttributes(mft, out void* attr)) && attr != null)
        {
            _ = Attributes_SetUINT32(attr, CODECAPI_AVLowLatencyMode, 1u);
            SafeRelease(ref attr);
        }

        if (Succeeded(QueryInterface(mft, IID_ICodecAPI, out void* codecApi)) && codecApi != null)
        {
            _ = CodecApi_SetUint32(codecApi, CODECAPI_AVLowLatencyMode, 1u);
            SafeRelease(ref codecApi);
        }

        if (Failed(ObserveResult(Transform_ProcessMessage(mft, MFT_MESSAGE_SET_D3D_MANAGER, (nuint)dxgiManager))))
        {
            SafeRelease(ref mft);
            return false;
        }

        if (Failed(ObserveResult(MFCreateMediaType(out void* inType))) || inType == null)
        {
            SafeRelease(ref mft);
            return false;
        }

        uint alignMask = isHevc ? 7u : 15u;
        uint initW = surfW != 0 ? ((surfW + alignMask) & ~alignMask) : 64u;
        uint initH = surfH != 0 ? ((surfH + alignMask) & ~alignMask) : 64u;

        _ = Attributes_SetGUID(inType, MF_MT_MAJOR_TYPE, MFMediaType_Video);
        _ = Attributes_SetGUID(inType, MF_MT_SUBTYPE, isHevc ? MFVideoFormat_HEVC : MFVideoFormat_H264);
        _ = Attributes_SetUINT32(inType, MF_MT_INTERLACE_MODE, MFVideoInterlace_Progressive);
        _ = Attributes_SetUINT64(inType, MF_MT_FRAME_SIZE, ((ulong)initW << 32) | initH);

        int hr = Transform_SetInputType(mft, 0, inType, 0);
        SafeRelease(ref inType);
        if (Failed(ObserveResult(hr)))
        {
            SafeRelease(ref mft);
            return false;
        }

        uint outW = initW;
        uint outH = initH;
        if (!SetMftNv12Output(mft, ref outW, ref outH))
        {
            SafeRelease(ref mft);
            return false;
        }

        _ = Transform_GetOutputStreamInfo(mft, 0, out MFT_OUTPUT_STREAM_INFO osi);
        _providerSuppliesSamples = (osi.dwFlags & MFT_OUTPUT_STREAM_PROVIDES_SAMPLES) != 0;
        if (!_providerSuppliesSamples)
        {
            if (Failed(ObserveResult(MFCreateSample(out _allocOutSample))) || _allocOutSample == null)
            {
                SafeRelease(ref mft);
                return false;
            }
        }

        _ = Transform_ProcessMessage(mft, MFT_MESSAGE_NOTIFY_BEGIN_STREAMING, 0);
        _ = Transform_ProcessMessage(mft, MFT_MESSAGE_NOTIFY_START_OF_STREAM, 0);
        _mft = mft;
        _outWidth = outW;
        _outHeight = outH;
        _initialized = true;
        return true;
    }

    private bool SetMftNv12Output(void* mft, ref uint outW, ref uint outH)
    {
        for (uint i = 0; ; i++)
        {
            if (Failed(ObserveResult(Transform_GetOutputAvailableType(mft, 0, i, out void* ot))) || ot == null)
                break;

            if (Succeeded(Attributes_GetGUID(ot, MF_MT_SUBTYPE, out Guid subtype)) && subtype == MFVideoFormat_NV12)
            {
                if (Succeeded(Attributes_GetUINT64(ot, MF_MT_FRAME_SIZE, out ulong fs)))
                {
                    outW = (uint)(fs >> 32);
                    outH = (uint)(fs & 0xFFFFFFFFu);
                }

                int hr = Transform_SetOutputType(mft, 0, ot, 0);
                SafeRelease(ref ot);
                return Succeeded(ObserveResult(hr));
            }

            SafeRelease(ref ot);
        }

        return false;
    }

    private static void* ActivateHevcDecoderMft(DxgiVideoMftDecoder? owner = null, void* manager = null, uint width = 0, uint height = 0)
    {
        if (!HasMftEnumEx)
            return null;

        MFT_REGISTER_TYPE_INFO inInfo = new() { guidMajorType = MFMediaType_Video, guidSubtype = MFVideoFormat_HEVC };
        MFT_REGISTER_TYPE_INFO outInfo = new() { guidMajorType = MFMediaType_Video, guidSubtype = MFVideoFormat_NV12 };

        int hr = MFTEnumEx(
            MFT_CATEGORY_VIDEO_DECODER,
            MFT_ENUM_FLAG_SYNCMFT | MFT_ENUM_FLAG_LOCALMFT | MFT_ENUM_FLAG_SORTANDFILTER,
            in inInfo,
            in outInfo,
            out void** activates,
            out uint count);

        if (Failed(hr) || activates == null || count == 0)
        {
            if (activates != null)
                CoTaskMemFree(activates);
            return null;
        }

        void* mft = null;
        for (uint i = 0; i < count; i++)
        {
            if (mft == null && activates[i] != null)
            {
                int status = Activate_ActivateObject(activates[i], IID_IMFTransform, out mft);
                if (Failed(status)) SafeRelease(ref mft);
                else if (mft != null && owner != null && !owner.ConfigureMft(mft, manager, width, height, true))
                {
                    // ConfigureMft consumed and released this incompatible candidate.
                    mft = null;
                    SafeRelease(ref owner._allocOutSample);
                    owner.FirstFailureHResult = null;
                }
            }
            ReleaseRaw(activates[i]);
        }

        CoTaskMemFree(activates);
        return mft;
    }

    private bool FeedH264Sample(ReadOnlySpan<byte> data, ulong pts)
    {
        void* samp = null;
        void* buf = null;
        try
        {
            if (Failed(ObserveResult(MFCreateSample(out samp))) || samp == null ||
                Failed(ObserveResult(MFCreateMemoryBuffer((uint)data.Length, out buf))) || buf == null)
            {
                return false;
            }

            if (Failed(ObserveResult(MediaBuffer_Lock(buf, out byte* ptr))) || ptr == null)
                return false;

            data.CopyTo(new Span<byte>(ptr, data.Length));
            _ = MediaBuffer_Unlock(buf);
            _ = MediaBuffer_SetCurrentLength(buf, (uint)data.Length);
            _ = Sample_AddBuffer(samp, buf);
            _ = Sample_SetSampleTime(samp, (long)pts);
            _ = Sample_SetSampleDuration(samp, 166667);

            return Submit(samp);
        }
        finally
        {
            SafeRelease(ref buf);
            SafeRelease(ref samp);
        }
    }

    private bool FeedHevcSample(ReadOnlySpan<byte> data, ulong pts)
    {
        if (_hevcAudSent)
        {
            int skip = GetLeadingHevcAudLength(data);
            data = data[skip..];
        }

        if (data.IsEmpty || data.Length > int.MaxValue - HevcTrailingAud.Length)
            return false;

        uint totalLen = (uint)(data.Length + HevcTrailingAud.Length);
        void* samp = null;
        void* buf = null;
        try
        {
            if (Failed(ObserveResult(MFCreateSample(out samp))) || samp == null ||
                Failed(ObserveResult(MFCreateMemoryBuffer(totalLen, out buf))) || buf == null)
            {
                return false;
            }

            if (Failed(ObserveResult(MediaBuffer_Lock(buf, out byte* ptr))) || ptr == null)
                return false;

            var dst = new Span<byte>(ptr, (int)totalLen);
            data.CopyTo(dst);
            HevcTrailingAud.CopyTo(dst[data.Length..]);
            _ = MediaBuffer_Unlock(buf);
            _ = MediaBuffer_SetCurrentLength(buf, totalLen);
            _ = Sample_AddBuffer(samp, buf);
            _ = Sample_SetSampleTime(samp, (long)pts);
            _ = Sample_SetSampleDuration(samp, 166667);

            if (Submit(samp))
            {
                _hevcAudSent = true;
                return true;
            }
            return false;
        }
        finally
        {
            SafeRelease(ref buf);
            SafeRelease(ref samp);
        }
    }

    private int DrainDecodedOutput(
        void* d3dDevice,
        void* d3dContext,
        ref Nv12GpuTexture dstTex,
        ReadOnlySpan<byte> retryPayload,
        bool isHevc)
    {
        var source = new TransformOutput(this, d3dDevice, d3dContext, ref dstTex, retryPayload, isHevc);
        int result = Drain(ref source);
        if (result < 0) FailAndRelease();
        return result;
    }

    private ref struct TransformOutput(DxgiVideoMftDecoder decoder, void* device, void* context,
        ref Nv12GpuTexture target, ReadOnlySpan<byte> payload, bool hevc) : IOutputSource
    {
        private readonly ref Nv12GpuTexture _target = ref target;
        private readonly ReadOnlySpan<byte> _payload = payload;
        private bool _changed, _retried;
        public OutputStep Read() => decoder.ReadOutput(device, context, ref _target, _payload, hevc,
            ref _changed, ref _retried);
    }

    private OutputStep ReadOutput(void* d3dDevice, void* d3dContext, ref Nv12GpuTexture dstTex,
        ReadOnlySpan<byte> retryPayload, bool isHevc, ref bool sawStreamChange, ref bool retriedInitial)
    {
        MFT_OUTPUT_DATA_BUFFER odb = new()
        {
            dwStreamID = 0,
            pSample = _providerSuppliesSamples ? null : _allocOutSample,
            dwStatus = 0,
            pEvents = null,
        };

        int hr = Transform_ProcessOutput(_mft, 0, 1, &odb, out _);
        SafeRelease(ref odb.pEvents);
        if (_providerSuppliesSamples && (hr == MF_E_TRANSFORM_STREAM_CHANGE || hr == MF_E_TRANSFORM_NEED_MORE_INPUT))
            SafeRelease(ref odb.pSample);

        if (hr == MF_E_TRANSFORM_STREAM_CHANGE)
        {
            uint nw = _outWidth;
            uint nh = _outHeight;
            if (!SetMftNv12Output(_mft, ref nw, ref nh))
            {
                return OutputStep.Failed;
            }
            _outWidth = nw;
            _outHeight = nh;
            sawStreamChange = true;
            return OutputStep.Retry;
        }

        if (hr == MF_E_TRANSFORM_NEED_MORE_INPUT)
        {
            if (!retryPayload.IsEmpty && _outputCount == 0 && sawStreamChange && !retriedInitial)
            {
                retriedInitial = true;
                bool reFed = isHevc
                    ? FeedHevcSample(retryPayload, _ptsCounter)
                    : FeedH264Sample(retryPayload, _ptsCounter);
                if (reFed)
                {
                    _ptsCounter += 166667;
                    return OutputStep.Retry;
                }
                return OutputStep.Failed;
            }
            return OutputStep.NeedInput;
        }

        if (Failed(ObserveResult(hr)) || odb.pSample == null)
        {
            if (_providerSuppliesSamples)
                SafeRelease(ref odb.pSample);
            return OutputStep.Failed;
        }

        void* obuf = null;
        void* dxgiBuf = null;
        void* decTex = null;
        bool copied = false;

        if (Succeeded(ObserveResult(Sample_GetBufferByIndex(odb.pSample, 0, out obuf))) && obuf != null &&
            Succeeded(ObserveResult(QueryInterface(obuf, IID_IMFDXGIBuffer, out dxgiBuf))) && dxgiBuf != null &&
            Succeeded(ObserveResult(DxgiBuffer_GetResource(dxgiBuf, IID_ID3D11Texture2D, out decTex))) && decTex != null)
        {
            _ = DxgiBuffer_GetSubresourceIndex(dxgiBuf, out uint subIdx);
            Texture2D_GetDesc(decTex, out D3D11_TEXTURE2D_DESC decDesc);
            if (decDesc.Format == DXGI_FORMAT_NV12 && dstTex.Ensure(d3dDevice, decDesc.Width, decDesc.Height))
            {
                Context_CopySubresourceRegion(d3dContext, dstTex.Texture, 0, 0, 0, 0, decTex, subIdx, null);
                copied = true;
            }
        }

        SafeRelease(ref decTex);
        SafeRelease(ref dxgiBuf);
        SafeRelease(ref obuf);
        if (_providerSuppliesSamples)
            SafeRelease(ref odb.pSample);

        if (!copied) return OutputStep.Failed;
        _outputCount++;
        return OutputStep.Copied;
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

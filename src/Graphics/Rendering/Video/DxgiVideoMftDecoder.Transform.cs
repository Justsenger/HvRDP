using static HvRDP.Graphics.D3D11ComInterop;

namespace HvRDP.Graphics;

internal sealed unsafe partial class DxgiVideoMftDecoder
{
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
}

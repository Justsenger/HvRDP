using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using static HvRDP.Graphics.D3D11ComInterop;

namespace HvRDP.Graphics;

internal sealed unsafe partial class DxgiVideoMftDecoder
{
    internal const uint HevcEnumerationFlags =
        MFT_ENUM_FLAG_SYNCMFT | MFT_ENUM_FLAG_LOCALMFT | MFT_ENUM_FLAG_SORTANDFILTER;
    private const int MaxNalTableBytes = 2048;
    private byte[]? _pendingHevcNalLengths;
    private MFVideoArea? _minimumDisplayAperture;
    private int _pendingHevcNalBytes;
    private bool _hevcNalLengthSet;
    private ulong _acceptedPts;
    private int _acceptedAudSkip;

    private bool InitDxgiMft(void* dxgiManager, uint surfW, uint surfH, bool isHevc)
    {
        if (!IsMediaFoundationLoaded || dxgiManager == null)
            return false;

        if (isHevc) return ActivateHevcDecoderMft(this, dxgiManager, surfW, surfH) != null;
        if (Failed(ObserveResult(CoCreateInstance(CLSID_CMSH264DecoderMFT, CLSCTX_INPROC_SERVER,
                IID_IMFTransform, out void* mft))) || mft == null) return false;
        return ConfigureMft(mft, dxgiManager, surfW, surfH, false);
    }

    private bool ConfigureLowLatency(void* mft)
    {
        int attrHr = Transform_GetAttributes(mft, out void* attr);
        bool hasAttributes = attrHr == S_OK && attr != null;
        if (hasAttributes)
            attrHr = Attributes_SetUINT32(attr, CODECAPI_AVLowLatencyMode, 1);
        SafeRelease(ref attr);

        int hr = QueryInterface(mft, IID_ICodecAPI, out void* api);
        try
        {
            if (Failed(hr) || api == null || CodecApi_IsSupported(api, CODECAPI_AVLowLatencyMode) != S_OK)
                return ObserveResult(attrHr) == S_OK && hasAttributes;

            // Match mstscax.dll: require SetValue(VT_UI4, 1) == S_OK without failing on delayed/unsupported GetValue readback.
            return ObserveResult(CodecApi_SetUint32(api, CODECAPI_AVLowLatencyMode, 1)) == S_OK;
        }
        finally { SafeRelease(ref api); }
    }

    // Ownership transfers to the decoder only after both streaming messages succeed.
    private bool ConfigureMft(void* mft, void* dxgiManager, uint surfW, uint surfH, bool isHevc)
    {
        void* inType = null;
        try
        {
            if (!ConfigureLowLatency(mft) ||
                Failed(ObserveResult(Transform_ProcessMessage(mft, MFT_MESSAGE_SET_D3D_MANAGER, (nuint)dxgiManager))) ||
                Failed(ObserveResult(MFCreateMediaType(out inType))) || inType == null)
                return false;

            uint alignMask = isHevc ? 7u : 15u;
            uint w = surfW != 0 ? ((surfW + alignMask) & ~alignMask) : 64u;
            uint h = surfH != 0 ? ((surfH + alignMask) & ~alignMask) : 64u;
            if (Failed(ObserveResult(Attributes_SetGUID(inType, MF_MT_MAJOR_TYPE, MFMediaType_Video))) ||
                Failed(ObserveResult(Attributes_SetGUID(inType, MF_MT_SUBTYPE, isHevc ? MFVideoFormat_HEVC : MFVideoFormat_H264))) ||
                Failed(ObserveResult(Attributes_SetUINT32(inType, MF_MT_INTERLACE_MODE, MFVideoInterlace_Progressive))) ||
                Failed(ObserveResult(Attributes_SetUINT64(inType, MF_MT_FRAME_SIZE, ((ulong)w << 32) | h))))
                return false;

            bool useLengths = isHevc && Succeeded(Attributes_SetUINT32(inType, MF_NALU_LENGTH_SET, 1u));
            if (Failed(ObserveResult(Transform_SetInputType(mft, 0, inType, 0))) ||
                !SetMftNv12Output(mft, w, h) ||
                Failed(ObserveResult(Transform_ProcessMessage(mft, MFT_MESSAGE_NOTIFY_BEGIN_STREAMING, 0))) ||
                Failed(ObserveResult(Transform_ProcessMessage(mft, MFT_MESSAGE_NOTIFY_START_OF_STREAM, 0))))
                return false;

            _hevcNalLengthSet = useLengths;
            _hevcAudSent = false;
            _mft = mft;
            mft = null;
            _initialized = true;
            return true;
        }
        finally
        {
            SafeRelease(ref inType);
            SafeRelease(ref mft);
        }
    }

    private bool SetMftNv12Output(void* mft, uint width, uint height)
    {
        int? rejected = null;
        for (uint i = 0; ; i++)
        {
            int hr = Transform_GetOutputAvailableType(mft, 0, i, out void* ot);
            try
            {
                if (Failed(hr) || ot == null)
                {
                    ObserveResult(hr == MF_E_NO_MORE_TYPES ? rejected ?? hr : hr);
                    return false;
                }
                if (Failed(Attributes_GetGUID(ot, MF_MT_SUBTYPE, out Guid subtype)) || subtype != MFVideoFormat_NV12)
                    continue;

                hr = Transform_SetOutputType(mft, 0, ot, 0);
                if (Failed(hr))
                {
                    rejected ??= hr;
                    continue;
                }

                if (Succeeded(Attributes_GetUINT64(ot, MF_MT_FRAME_SIZE, out ulong fs)))
                    (width, height) = ((uint)(fs >> 32), (uint)fs);
                if (!Nv12GpuTexture.TryReadMinimumDisplayAperture(ot, out MFVideoArea? aperture, out int apertureHr))
                {
                    ObserveResult(apertureHr);
                    return false;
                }
                if (!RefreshOutputStream(mft, width, height))
                    return false;
                _minimumDisplayAperture = aperture;
                return true;
            }
            finally { SafeRelease(ref ot); }
        }
    }

    private bool RefreshOutputStream(void* mft, uint width, uint height)
    {
        const uint canProvideSamples = 0x200;
        SafeRelease(ref _allocOutSample);
        if (Failed(ObserveResult(Transform_GetOutputStreamInfo(mft, 0, out var info))))
            return false;

        _providerSuppliesSamples = (info.dwFlags & (MFT_OUTPUT_STREAM_PROVIDES_SAMPLES | canProvideSamples)) != 0;
        _outWidth = width;
        _outHeight = height;
        return true;
    }

    [LibraryImport("mfplat.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int MFCreateDXGISurfaceBuffer(Guid* iid, void* surface, uint index, int bottomUp, void** buffer);

    // Caller-supplied output still has to expose IMFDXGIBuffer. Allocate lazily on the
    // device passed to ReadOutput, after the current media type has been committed.
    private bool EnsureOutputSample(void* device)
    {
        if (_providerSuppliesSamples || _allocOutSample != null) return true;
        if (_outWidth == 0 || _outHeight == 0 || ((_outWidth | _outHeight) & 1) != 0) return false;
        const uint bindDecoder = 0x200;
        D3D11_TEXTURE2D_DESC desc = new()
        {
            Width = _outWidth, Height = _outHeight, MipLevels = 1, ArraySize = 1,
            Format = DXGI_FORMAT_NV12, SampleDesc = new() { Count = 1 }, BindFlags = bindDecoder
        };
        void* texture = null;
        void* buffer = null;
        void* sample = null;
        try
        {
            Guid iid = IID_ID3D11Texture2D;
            if (Failed(ObserveResult(Device_CreateTexture2D(device, in desc, out texture))) || texture == null ||
                Failed(ObserveResult(MFCreateDXGISurfaceBuffer(&iid, texture, 0, 0, &buffer))) || buffer == null ||
                Failed(ObserveResult(MFCreateSample(out sample))) || sample == null ||
                Failed(ObserveResult(Sample_AddBuffer(sample, buffer))))
                return false;
            _allocOutSample = sample;
            sample = null;
            return true;
        }
        finally
        {
            SafeRelease(ref sample);
            SafeRelease(ref buffer);
            SafeRelease(ref texture);
        }
    }

    // A missing optional ASYNC attribute is compatible with the synchronous enumeration.
    // A failing attribute store is not evidence that the transform is synchronous.
    internal static bool IsSynchronousHevc(int hr, uint asyncValue) =>
        hr == MF_E_ATTRIBUTENOTFOUND || (hr == S_OK && asyncValue == 0);

    private static bool CheckHevcCandidate(void* mft, DxgiVideoMftDecoder? owner)
    {
        int hr = Transform_GetAttributes(mft, out void* attr);
        try
        {
            if (Failed(hr) || attr == null)
            {
                owner?.ObserveResult(hr);
                return false;
            }
            hr = Attributes_GetUINT32(attr, MF_TRANSFORM_ASYNC, out uint asyncValue);
            if (IsSynchronousHevc(hr, asyncValue)) return true;
            owner?.ObserveResult(hr);
            return false;
        }
        finally { SafeRelease(ref attr); }
    }

    private static void* ActivateHevcDecoderMft(DxgiVideoMftDecoder? owner = null, void* manager = null, uint width = 0, uint height = 0)
    {
        if (!HasMftEnumEx) return null;
        MFT_REGISTER_TYPE_INFO input = new() { guidMajorType = MFMediaType_Video, guidSubtype = MFVideoFormat_HEVC };
        MFT_REGISTER_TYPE_INFO output = new() { guidMajorType = MFMediaType_Video, guidSubtype = MFVideoFormat_NV12 };
        int hr = MFTEnumEx(MFT_CATEGORY_VIDEO_DECODER, HevcEnumerationFlags, in input, in output,
            out void** activates, out uint count);
        try
        {
            if (Failed(hr) || activates == null)
            {
                owner?.ObserveResult(hr);
                return null;
            }

            for (uint i = 0; i < count; i++)
            {
                if (activates[i] == null) continue;
                hr = Activate_ActivateObject(activates[i], IID_IMFTransform, out void* mft);
                owner?.ObserveResult(hr);
                if (Failed(hr) || mft == null || !CheckHevcCandidate(mft, owner))
                {
                    SafeRelease(ref mft);
                    continue;
                }
                if (owner == null) return mft;
                if (!owner.ConfigureMft(mft, manager, width, height, true)) continue;
                owner.FirstFailureHResult = null;
                return mft;
            }
            return null;
        }
        finally
        {
            if (activates != null)
            {
                for (uint i = 0; i < count; i++) ReleaseRaw(activates[i]);
                CoTaskMemFree(activates);
            }
        }
    }

    // Keep the exact table alive through NOTACCEPTING and any first-frame replay.
    internal int ProcessHevcFrame(void* device, void* context, ref Nv12GpuTexture target,
        ReadOnlySpan<byte> data, ReadOnlySpan<byte> nalLengths)
    {
        if (_mft == null || _failed || device == null || context == null || data.IsEmpty) return -1;
        if (nalLengths.IsEmpty) return ProcessFrame(device, context, ref target, data, true);
        if (!ValidNalLengths(nalLengths, data.Length)) return -1;

        byte[] table = ArrayPool<byte>.Shared.Rent(nalLengths.Length);
        try
        {
            nalLengths.CopyTo(table);
            _pendingHevcNalLengths = table;
            _pendingHevcNalBytes = nalLengths.Length;
            return ProcessFrame(device, context, ref target, data, true);
        }
        finally
        {
            _pendingHevcNalLengths = null;
            _pendingHevcNalBytes = 0;
            ArrayPool<byte>.Shared.Return(table);
        }
    }

    internal static bool ValidNalLengths(ReadOnlySpan<byte> lengths, int remaining)
    {
        if (remaining <= 0 || lengths.IsEmpty || lengths.Length > MaxNalTableBytes || (lengths.Length & 3) != 0)
            return false;
        // Mirror the channel's exact-sum check. Zero entries consume a table slot, not payload.
        while (!lengths.IsEmpty)
        {
            uint n = BinaryPrimitives.ReadUInt32LittleEndian(lengths);
            if (n > remaining) return false;
            remaining -= (int)n;
            lengths = lengths[4..];
        }
        return remaining == 0;
    }

    internal static int ScanHevcNalLengths(ReadOnlySpan<byte> data, Span<byte> table)
    {
        int written = 0;
        ReadOnlySpan<byte> startCode = [0, 0, 1];
        while (!data.IsEmpty)
        {
            int prefix = data.StartsWith(startCode) ? 3 : data.StartsWith((ReadOnlySpan<byte>)[0, 0, 0, 1]) ? 4 : 0;
            if (prefix == 0 || written + 4 > Math.Min(MaxNalTableBytes, table.Length)) return 0;
            int next = data[prefix..].IndexOf(startCode);
            int size = next < 0 ? data.Length : prefix + next;
            if (next > 0 && data[size - 1] == 0) size--;
            if (size < prefix + 2) return 0;
            BinaryPrimitives.WriteUInt32LittleEndian(table[written..], (uint)size);
            written += 4;
            data = data[size..];
        }
        return written;
    }

    private bool FeedH264Sample(ReadOnlySpan<byte> data, ulong pts) =>
        FeedSample(data, pts, default, default);

    private bool FeedHevcSample(ReadOnlySpan<byte> data, ulong pts, bool replay = false)
    {
        if (_hevcNalLengthSet)
        {
            if (_pendingHevcNalLengths != null)
                return FeedSample(data, pts, _pendingHevcNalLengths.AsSpan(0, _pendingHevcNalBytes), default);

            Span<byte> table = stackalloc byte[MaxNalTableBytes];
            int bytes = ScanHevcNalLengths(data, table);
            return bytes > 0 && FeedSample(data, pts, table[..bytes], default);
        }

        int skip = replay ? _acceptedAudSkip : _hevcAudSent ? GetLeadingHevcAudLength(data) : 0;
        if (!FeedSample(data[skip..], pts, default, HevcTrailingAud)) return false;
        _acceptedAudSkip = skip;
        _hevcAudSent = true;
        return true;
    }

    private bool FeedSample(ReadOnlySpan<byte> data, ulong pts, ReadOnlySpan<byte> lengths, ReadOnlySpan<byte> suffix)
    {
        if (data.IsEmpty || data.Length > int.MaxValue - suffix.Length) return false;
        int size = data.Length + suffix.Length;
        void* sample = null;
        void* buffer = null;
        try
        {
            if (Failed(ObserveResult(MFCreateSample(out sample))) || sample == null ||
                Failed(ObserveResult(MFCreateMemoryBuffer((uint)size, out buffer))) || buffer == null ||
                Failed(ObserveResult(MediaBuffer_Lock(buffer, out byte* ptr))) || ptr == null)
                return false;
            var dst = new Span<byte>(ptr, size);
            data.CopyTo(dst);
            suffix.CopyTo(dst[data.Length..]);
            if (Failed(ObserveResult(MediaBuffer_Unlock(buffer))) ||
                Failed(ObserveResult(MediaBuffer_SetCurrentLength(buffer, (uint)size))) ||
                Failed(ObserveResult(Sample_AddBuffer(sample, buffer))) ||
                Failed(ObserveResult(Sample_SetSampleTime(sample, (long)pts))) ||
                Failed(ObserveResult(Sample_SetSampleDuration(sample, 166667))) ||
                (!lengths.IsEmpty && Failed(ObserveResult(Attributes_SetBlob(sample, MF_NALU_LENGTH_INFORMATION, lengths)))) ||
                !Submit(sample))
                return false;
            _acceptedPts = pts;
            return true;
        }
        finally
        {
            SafeRelease(ref buffer);
            SafeRelease(ref sample);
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
        if (!EnsureOutputSample(d3dDevice)) return OutputStep.Failed;
        MFT_OUTPUT_DATA_BUFFER odb = new() { pSample = _providerSuppliesSamples ? null : _allocOutSample };
        int hr = Transform_ProcessOutput(_mft, 0, 1, &odb, out _);
        SafeRelease(ref odb.pEvents);
        // Release according to the contract in effect for THIS call, before renegotiating.
        bool releaseOutput = _providerSuppliesSamples || odb.pSample != _allocOutSample;
        if (Failed(hr) && releaseOutput) SafeRelease(ref odb.pSample);

        if (hr == MF_E_TRANSFORM_STREAM_CHANGE)
        {
            if (!SetMftNv12Output(_mft, _outWidth, _outHeight)) return OutputStep.Failed;
            sawStreamChange = true;
            return OutputStep.Retry;
        }

        if (hr == MF_E_TRANSFORM_NEED_MORE_INPUT)
        {
            if (retryPayload.IsEmpty || _outputCount != 0 || !sawStreamChange || retriedInitial)
                return OutputStep.NeedInput;
            retriedInitial = true;
            bool reFed = isHevc
                ? FeedHevcSample(retryPayload, _acceptedPts, replay: true)
                : FeedH264Sample(retryPayload, _acceptedPts);
            return reFed ? OutputStep.Retry : OutputStep.Failed;
        }

        if (Failed(ObserveResult(hr))) return OutputStep.Failed;
        const uint noSample = 0x300;
        if ((odb.dwStatus & noSample) == noSample)
        {
            if (releaseOutput) SafeRelease(ref odb.pSample);
            return OutputStep.NeedInput;
        }
        if (odb.pSample == null) return OutputStep.Failed;

        void* obuf = null;
        void* dxgiBuf = null;
        void* decTex = null;
        try
        {
            if (Failed(ObserveResult(Sample_GetBufferByIndex(odb.pSample, 0, out obuf))) || obuf == null ||
                Failed(ObserveResult(QueryInterface(obuf, IID_IMFDXGIBuffer, out dxgiBuf))) || dxgiBuf == null ||
                Failed(ObserveResult(DxgiBuffer_GetResource(dxgiBuf, IID_ID3D11Texture2D, out decTex))) || decTex == null ||
                !Succeeded(ObserveResult(DxgiBuffer_GetSubresourceIndex(dxgiBuf, out uint subIdx))))
                return OutputStep.Failed;

        if (!dstTex.TryCopyFrom(d3dDevice, d3dContext, decTex, subIdx, _minimumDisplayAperture))
                return OutputStep.Failed;
            _outputCount++;
            return OutputStep.Copied;
        }
        finally
        {
            SafeRelease(ref decTex);
            SafeRelease(ref dxgiBuf);
            SafeRelease(ref obuf);
            if (releaseOutput) SafeRelease(ref odb.pSample);
        }
    }
}

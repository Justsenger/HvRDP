using System.Runtime.InteropServices;

namespace HvRDP.Graphics;

internal static unsafe partial class D3D11ComInterop
{
    [StructLayout(LayoutKind.Sequential)]
    internal struct MFT_REGISTER_TYPE_INFO
    {
        public Guid guidMajorType;
        public Guid guidSubtype;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct MFT_OUTPUT_STREAM_INFO
    {
        public uint dwFlags;
        public uint cbSize;
        public uint cbAlignment;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct MFT_OUTPUT_DATA_BUFFER
    {
        public uint dwStreamID;
        public void* pSample;
        public uint dwStatus;
        public void* pEvents;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct MFOffset
    {
        public ushort Fract;
        public short Value;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct MFVideoArea
    {
        public MFOffset OffsetX;
        public MFOffset OffsetY;
        public int Width;
        public int Height;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct ComVariant
    {
        public ushort vt;
        public ushort wReserved1;
        public ushort wReserved2;
        public ushort wReserved3;
        public nuint ulValOrPtr0;
        public nuint ptr1;
    }

    // Media Foundation COM methods

    public static int DxgiManager_ResetDevice(void* mgr, void* d3dDevice, uint resetToken)
        => ((delegate* unmanaged[Stdcall]<void*, void*, uint, int>)Vtbl(mgr)[7])(mgr, d3dDevice, resetToken);

    public static int Attributes_GetUINT32(void* attr, in Guid key, out uint value)
    {
        Guid k = key;
        uint v = 0;
        int hr = ((delegate* unmanaged[Stdcall]<void*, Guid*, uint*, int>)Vtbl(attr)[7])(attr, &k, &v);
        value = v;
        return hr;
    }

    public static int Attributes_GetUINT64(void* attr, in Guid key, out ulong value)
    {
        Guid k = key;
        ulong v = 0;
        int hr = ((delegate* unmanaged[Stdcall]<void*, Guid*, ulong*, int>)Vtbl(attr)[8])(attr, &k, &v);
        value = v;
        return hr;
    }

    public static int Attributes_GetGUID(void* attr, in Guid key, out Guid value)
    {
        Guid k = key;
        Guid v = default;
        int hr = ((delegate* unmanaged[Stdcall]<void*, Guid*, Guid*, int>)Vtbl(attr)[10])(attr, &k, &v);
        value = v;
        return hr;
    }

    public static int Attributes_GetBlobSize(void* attr, in Guid key, out uint size)
    {
        Guid k = key;
        uint cb = 0;
        int hr = ((delegate* unmanaged[Stdcall]<void*, Guid*, uint*, int>)Vtbl(attr)[14])(attr, &k, &cb);
        size = cb;
        return hr;
    }

    public static int Attributes_GetBlob(void* attr, in Guid key, Span<byte> destination, out uint bytesWritten)
    {
        Guid k = key;
        uint cb = 0;
        fixed (byte* p = destination)
        {
            int hr = ((delegate* unmanaged[Stdcall]<void*, Guid*, byte*, uint, uint*, int>)Vtbl(attr)[15])(attr, &k, p, (uint)destination.Length, &cb);
            bytesWritten = cb;
            return hr;
        }
    }

    public static int Attributes_SetUINT32(void* attr, in Guid key, uint value)
    {
        Guid k = key;
        return ((delegate* unmanaged[Stdcall]<void*, Guid*, uint, int>)Vtbl(attr)[21])(attr, &k, value);
    }

    public static int Attributes_SetUINT64(void* attr, in Guid key, ulong value)
    {
        Guid k = key;
        return ((delegate* unmanaged[Stdcall]<void*, Guid*, ulong, int>)Vtbl(attr)[22])(attr, &k, value);
    }

    public static int Attributes_SetGUID(void* attr, in Guid key, in Guid value)
    {
        Guid k = key;
        Guid v = value;
        return ((delegate* unmanaged[Stdcall]<void*, Guid*, Guid*, int>)Vtbl(attr)[24])(attr, &k, &v);
    }

    public static int Attributes_SetBlob(void* attr, in Guid key, ReadOnlySpan<byte> value)
    {
        Guid k = key;
        fixed (byte* p = value)
            return ((delegate* unmanaged[Stdcall]<void*, Guid*, byte*, uint, int>)Vtbl(attr)[26])(attr, &k, p, (uint)value.Length);
    }

    public static int MediaBuffer_Lock(void* buf, out byte* ptr)
    {
        byte* p = null;
        int hr = ((delegate* unmanaged[Stdcall]<void*, byte**, uint*, uint*, int>)Vtbl(buf)[3])(buf, &p, null, null);
        ptr = p;
        return hr;
    }

    public static int MediaBuffer_Unlock(void* buf)
        => ((delegate* unmanaged[Stdcall]<void*, int>)Vtbl(buf)[4])(buf);

    public static int MediaBuffer_SetCurrentLength(void* buf, uint length)
        => ((delegate* unmanaged[Stdcall]<void*, uint, int>)Vtbl(buf)[6])(buf, length);

    public static int DxgiBuffer_GetResource(void* dxgiBuf, in Guid iid, out void* resource)
    {
        Guid local = iid;
        void* p = null;
        int hr = ((delegate* unmanaged[Stdcall]<void*, Guid*, void**, int>)Vtbl(dxgiBuf)[3])(dxgiBuf, &local, &p);
        resource = p;
        return hr;
    }

    public static int DxgiBuffer_GetSubresourceIndex(void* dxgiBuf, out uint subresource)
    {
        uint idx = 0;
        int hr = ((delegate* unmanaged[Stdcall]<void*, uint*, int>)Vtbl(dxgiBuf)[4])(dxgiBuf, &idx);
        subresource = idx;
        return hr;
    }

    public static int Sample_SetSampleTime(void* sample, long hnsTime)
        => ((delegate* unmanaged[Stdcall]<void*, long, int>)Vtbl(sample)[36])(sample, hnsTime);

    public static int Sample_SetSampleDuration(void* sample, long hnsDuration)
        => ((delegate* unmanaged[Stdcall]<void*, long, int>)Vtbl(sample)[38])(sample, hnsDuration);

    public static int Sample_GetBufferByIndex(void* sample, uint index, out void* buffer)
    {
        void* p = null;
        int hr = ((delegate* unmanaged[Stdcall]<void*, uint, void**, int>)Vtbl(sample)[40])(sample, index, &p);
        buffer = p;
        return hr;
    }

    public static int Sample_AddBuffer(void* sample, void* buffer)
        => ((delegate* unmanaged[Stdcall]<void*, void*, int>)Vtbl(sample)[42])(sample, buffer);

    public static int Activate_ActivateObject(void* activate, in Guid iid, out void* obj)
    {
        Guid local = iid;
        void* p = null;
        int hr = ((delegate* unmanaged[Stdcall]<void*, Guid*, void**, int>)Vtbl(activate)[33])(activate, &local, &p);
        obj = p;
        return hr;
    }

    public static int Transform_GetOutputStreamInfo(void* mft, uint streamId, out MFT_OUTPUT_STREAM_INFO info)
    {
        MFT_OUTPUT_STREAM_INFO osi = default;
        int hr = ((delegate* unmanaged[Stdcall]<void*, uint, MFT_OUTPUT_STREAM_INFO*, int>)Vtbl(mft)[7])(mft, streamId, &osi);
        info = osi;
        return hr;
    }

    public static int Transform_GetAttributes(void* mft, out void* attributes)
    {
        void* p = null;
        int hr = ((delegate* unmanaged[Stdcall]<void*, void**, int>)Vtbl(mft)[8])(mft, &p);
        attributes = p;
        return hr;
    }

    public static int Transform_GetOutputAvailableType(void* mft, uint streamId, uint typeIndex, out void* mediaType)
    {
        void* p = null;
        int hr = ((delegate* unmanaged[Stdcall]<void*, uint, uint, void**, int>)Vtbl(mft)[14])(mft, streamId, typeIndex, &p);
        mediaType = p;
        return hr;
    }

    public static int Transform_SetInputType(void* mft, uint streamId, void* mediaType, uint flags)
        => ((delegate* unmanaged[Stdcall]<void*, uint, void*, uint, int>)Vtbl(mft)[15])(mft, streamId, mediaType, flags);

    public static int Transform_SetOutputType(void* mft, uint streamId, void* mediaType, uint flags)
        => ((delegate* unmanaged[Stdcall]<void*, uint, void*, uint, int>)Vtbl(mft)[16])(mft, streamId, mediaType, flags);

    public static int Transform_ProcessMessage(void* mft, int message, nuint param)
        => ((delegate* unmanaged[Stdcall]<void*, int, nuint, int>)Vtbl(mft)[23])(mft, message, param);

    public static int Transform_ProcessInput(void* mft, uint streamId, void* sample, uint flags)
        => ((delegate* unmanaged[Stdcall]<void*, uint, void*, uint, int>)Vtbl(mft)[24])(mft, streamId, sample, flags);

    public static int Transform_ProcessOutput(void* mft, uint flags, uint bufferCount, MFT_OUTPUT_DATA_BUFFER* outputBuffers, out uint status)
    {
        uint st = 0;
        int hr = ((delegate* unmanaged[Stdcall]<void*, uint, uint, MFT_OUTPUT_DATA_BUFFER*, uint*, int>)Vtbl(mft)[25])(mft, flags, bufferCount, outputBuffers, &st);
        status = st;
        return hr;
    }

    public static int CodecApi_IsSupported(void* codecApi, in Guid api)
    {
        Guid k = api;
        return ((delegate* unmanaged[Stdcall]<void*, Guid*, int>)Vtbl(codecApi)[3])(codecApi, &k);
    }

    public static int CodecApi_GetUint32(void* codecApi, in Guid api, out uint value)
    {
        Guid k = api;
        ComVariant v = default;
        int hr = ((delegate* unmanaged[Stdcall]<void*, Guid*, ComVariant*, int>)Vtbl(codecApi)[8])(codecApi, &k, &v);
        value = v.vt == VT_UI4 ? (uint)v.ulValOrPtr0 : 0u;
        return hr;
    }

    public static int CodecApi_SetUint32(void* codecApi, in Guid api, uint value)
    {
        Guid k = api;
        ComVariant v = new()
        {
            vt = VT_UI4,
            ulValOrPtr0 = value,
        };
        return ((delegate* unmanaged[Stdcall]<void*, Guid*, ComVariant*, int>)Vtbl(codecApi)[9])(codecApi, &k, &v);
    }
}

using System.Buffers.Binary;
using System.Runtime.InteropServices;
using HvRDP.Memory;

namespace HvRDP.Channels;

/// <summary>
/// Hyper-V Basic Session shared-memory Frame Buffer Redirection DVC (<c>Microsoft::Windows::RDS::Frame_Buffer::Control::v08.01</c>).
/// Strictly validates 36-char GUID object names under <c>Global\Microsoft::Windows::RDS::FBR-</c>,
/// reserves <see cref="FrameCompositor"/> storage <b>before</b> waiting on VMMS's mutex (deadlock-free lock order),
/// copies only dirty or full regions, zeroes the 16-byte dirty rectangle header before <c>ReleaseMutex</c>,
/// and drives incremental updates from a dedicated kernel event wait thread.
/// </summary>
internal sealed unsafe partial class FbrBasicChannel : IDynamicChannelListener, IDynamicChannelInstance, IDisposable
{
    public const string FbrChannelName = "Microsoft::Windows::RDS::Frame_Buffer::Control::v08.01";
    private const string GlobalFbrObjectPrefix = @"Global\Microsoft::Windows::RDS::FBR-";

    private const uint TokenQuery = 0x0008;
    private const int TokenGroupsInfoClass = 2;
    private const uint SeGroupLogonId = 0xC0000000u;
    private const int SecurityMaxSidSize = 68;

    private const uint SynchronizeAccess = 0x00100000u;
    private const uint FileMapWrite = 0x0002u;
    private const uint FileMapRead = 0x0004u;

    private const uint WaitObject0 = 0x00000000u;
    private const uint WaitAbandoned0 = 0x00000080u;
    private const uint InfiniteTimeout = 0xFFFFFFFFu;

    internal const uint ErrorSuccess = 0;
    internal const uint ErrorInvalidData = 13;
    internal const uint ErrorNotEnoughMemory = 8;
    internal const uint ErrorCancelled = 1223;

    [StructLayout(LayoutKind.Sequential)]
    private struct SID_AND_ATTRIBUTES
    {
        public nint Sid;
        public uint Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SYSTEM_INFO
    {
        public uint dwOemId;
        public uint dwPageSize;
        public nint lpMinimumApplicationAddress;
        public nint lpMaximumApplicationAddress;
        public nint dwActiveProcessorMask;
        public uint dwNumberOfProcessors;
        public uint dwProcessorType;
        public uint dwAllocationGranularity;
        public ushort wProcessorLevel;
        public ushort wProcessorRevision;
    }

    [LibraryImport("kernel32.dll", EntryPoint = "GetCurrentProcess")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial nint GetCurrentProcess();

    [LibraryImport("advapi32.dll", EntryPoint = "OpenProcessToken", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool OpenProcessToken(nint processHandle, uint desiredAccess, out nint tokenHandle);

    [LibraryImport("advapi32.dll", EntryPoint = "GetTokenInformation", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetTokenInformation(
        nint tokenHandle,
        int tokenInformationClass,
        void* tokenInformation,
        uint tokenInformationLength,
        out uint returnLength);

    [LibraryImport("advapi32.dll", EntryPoint = "IsValidSid")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsValidSid(nint pSid);

    [LibraryImport("advapi32.dll", EntryPoint = "GetLengthSid")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial uint GetLengthSid(nint pSid);

    [LibraryImport("kernel32.dll", EntryPoint = "CreateEventW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial nint CreateEventW(
        void* lpEventAttributes,
        [MarshalAs(UnmanagedType.Bool)] bool bManualReset,
        [MarshalAs(UnmanagedType.Bool)] bool bInitialState,
        string? lpName);

    [LibraryImport("kernel32.dll", EntryPoint = "SetEvent", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetEvent(nint hEvent);

    [LibraryImport("kernel32.dll", EntryPoint = "ResetEvent", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ResetEvent(nint hEvent);

    [LibraryImport("kernel32.dll", EntryPoint = "OpenEventW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial nint OpenEventW(uint dwDesiredAccess, [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle, string lpName);

    [LibraryImport("kernel32.dll", EntryPoint = "OpenMutexW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial nint OpenMutexW(uint dwDesiredAccess, [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle, string lpName);

    [LibraryImport("kernel32.dll", EntryPoint = "ReleaseMutex", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ReleaseMutex(nint hMutex);

    [LibraryImport("kernel32.dll", EntryPoint = "OpenFileMappingW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial nint OpenFileMappingW(uint dwDesiredAccess, [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle, string lpName);

    [LibraryImport("kernel32.dll", EntryPoint = "MapViewOfFile", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial byte* MapViewOfFile(
        nint hFileMappingObject,
        uint dwDesiredAccess,
        uint dwFileOffsetHigh,
        uint dwFileOffsetLow,
        nuint dwNumberOfBytesToMap);

    [LibraryImport("kernel32.dll", EntryPoint = "UnmapViewOfFile", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool UnmapViewOfFile(void* lpBaseAddress);

    [LibraryImport("kernel32.dll", EntryPoint = "WaitForMultipleObjects", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial uint WaitForMultipleObjects(
        uint nCount,
        nint* lpHandles,
        [MarshalAs(UnmanagedType.Bool)] bool bWaitAll,
        uint dwMilliseconds);

    [LibraryImport("kernel32.dll", EntryPoint = "CloseHandle", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint hObject);

    [LibraryImport("kernel32.dll", EntryPoint = "GetSystemInfo")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial void GetSystemInfo(out SYSTEM_INFO lpSystemInfo);

    private readonly FrameCompositor _compositor;
    private readonly nint _sessionStopEvent;
    private readonly Action _notifyFrameReady;
    private readonly Action<HvRdpProtocolException> _notifyFatalError;

    private nint _channelStopEvent;
    private nint _vmmsEvent;
    private nint _vmmsMutex;
    private nint _vmmsMapping;
    private byte* _mappedHeader;
    private byte* _mappedPixels;
    private int _width;
    private int _height;
    private bool _bottomUp;
    private Thread? _waitThread;
    private Action<ReadOnlySpan<byte>>? _sendDvc;
    private bool _disposed;

    public FbrBasicChannel(
        FrameCompositor compositor,
        nint sessionStopEvent,
        Action notifyFrameReady,
        Action<HvRdpProtocolException> notifyFatalError)
    {
        _compositor = compositor;
        _sessionStopEvent = sessionStopEvent;
        _notifyFrameReady = notifyFrameReady;
        _notifyFatalError = notifyFatalError;
        _channelStopEvent = CreateEventW(null, true, false, null);
        if (_channelStopEvent == 0)
            throw new OutOfMemoryException("Failed to create FBR stop event.");
    }

    public string ChannelName => FbrChannelName;

    public IDynamicChannelInstance? AcceptChannel(uint dynamicChannelId, Action<ReadOnlySpan<byte>> sendCallback)
    {
        _ = dynamicChannelId;
        StopMapping();
        _sendDvc = sendCallback;
        return this;
    }

    public void OnOpen()
    {
        byte[] hello = BuildLogonSidHelloPdu();
        _sendDvc?.Invoke(hello);
    }

    public void OnDataReceived(ReadOnlySpan<byte> data)
    {
        if (data.Length is < 33 or > 2048)
            throw new HvRdpProtocolException(HvRdpErrorCode.FbrSharedMemoryFailed, $"Invalid FBR setup PDU length {data.Length}.");

        uint totalLen = BinaryPrimitives.ReadUInt32LittleEndian(data[0..4]);
        uint msgType = BinaryPrimitives.ReadUInt32LittleEndian(data[4..8]);
        if (totalLen != (uint)data.Length || msgType != 2u)
            throw new HvRdpProtocolException(HvRdpErrorCode.FbrSharedMemoryFailed, $"Unexpected FBR setup header (len={totalLen}, type={msgType}).");

        uint mapOff = BinaryPrimitives.ReadUInt32LittleEndian(data[9..13]);
        uint mapLen = BinaryPrimitives.ReadUInt32LittleEndian(data[13..17]);
        uint mtxOff = BinaryPrimitives.ReadUInt32LittleEndian(data[17..21]);
        uint mtxLen = BinaryPrimitives.ReadUInt32LittleEndian(data[21..25]);
        uint evtOff = BinaryPrimitives.ReadUInt32LittleEndian(data[25..29]);
        uint evtLen = BinaryPrimitives.ReadUInt32LittleEndian(data[29..33]);

        if (mapOff != 33u ||
            (ulong)mtxOff != (ulong)mapOff + mapLen ||
            (ulong)evtOff != (ulong)mtxOff + mtxLen ||
            (ulong)evtOff + evtLen != (ulong)data.Length)
        {
            throw new HvRdpProtocolException(HvRdpErrorCode.FbrSharedMemoryFailed, "FBR object offset table is non-contiguous or out of bounds.");
        }

        if (!TryBuildFbrObjectName(data, mapOff, mapLen, out string mappingName) ||
            !TryBuildFbrObjectName(data, mtxOff, mtxLen, out string mutexName) ||
            !TryBuildFbrObjectName(data, evtOff, evtLen, out string eventName))
        {
            throw new HvRdpProtocolException(HvRdpErrorCode.FbrSharedMemoryFailed, "FBR object GUID validation rejected untrusted object name.");
        }

        StopMapping();
        _ = ResetEvent(_channelStopEvent);

        _vmmsEvent = OpenEventW(SynchronizeAccess, false, eventName);
        _vmmsMutex = OpenMutexW(SynchronizeAccess, false, mutexName);
        _vmmsMapping = OpenFileMappingW(FileMapRead | FileMapWrite, false, mappingName);

        if (_vmmsEvent == 0 || _vmmsMutex == 0 || _vmmsMapping == 0)
        {
            int err = Marshal.GetLastWin32Error();
            StopMapping();
            throw new HvRdpProtocolException(HvRdpErrorCode.FbrSharedMemoryFailed, $"Failed to open VMMS FBR kernel objects (Win32 error {err}).");
        }

        _mappedHeader = MapViewOfFile(_vmmsMapping, FileMapRead | FileMapWrite, 0, 0, 56);
        if (_mappedHeader == null)
        {
            int err = Marshal.GetLastWin32Error();
            StopMapping();
            throw new HvRdpProtocolException(HvRdpErrorCode.FbrSharedMemoryFailed, $"MapViewOfFile(header) failed (Win32 error {err}).");
        }

        nint* waits = stackalloc nint[3] { _channelStopEvent, _sessionStopEvent, _vmmsMutex };
        uint wait = WaitForMultipleObjects(3, waits, false, 3000);
        if (wait != WaitObject0 + 2 && wait != WaitAbandoned0 + 2)
        {
            StopMapping();
            throw new HvRdpProtocolException(HvRdpErrorCode.FbrSharedMemoryFailed, "Timed out or cancelled waiting for VMMS FBR initial header mutex.");
        }

        int rawW = ReadInt32(_mappedHeader + 20);
        int rawH = ReadInt32(_mappedHeader + 24);
        bool headerValid =
            ReadUInt32(_mappedHeader + 16) == 40u &&
            rawW > 0 && rawW <= HvRdpLimits.MaxSurfaceDimension &&
            rawH != 0 && rawH >= -HvRdpLimits.MaxSurfaceDimension && rawH <= HvRdpLimits.MaxSurfaceDimension &&
            ReadUInt16(_mappedHeader + 28) == 1 &&
            ReadUInt16(_mappedHeader + 30) == 32 &&
            ReadUInt32(_mappedHeader + 32) == 0u;

        bool bottomUp = rawH > 0;
        int absH = rawH < 0 ? -rawH : rawH;
        long pixelBytes = (long)rawW * absH * 4L;
        headerValid = headerValid && pixelBytes > 0 && pixelBytes <= HvRdpLimits.MaxFrameBufferBytes;

        if (!ReleaseMutex(_vmmsMutex))
        {
            int err = Marshal.GetLastWin32Error();
            StopMapping();
            throw new HvRdpProtocolException(HvRdpErrorCode.FbrSharedMemoryFailed, $"ReleaseMutex(initial) failed (Win32 error {err}).");
        }

        if (!headerValid)
        {
            StopMapping();
            throw new HvRdpProtocolException(HvRdpErrorCode.FbrSharedMemoryFailed, $"Invalid FBR BITMAPINFOHEADER ({rawW}x{rawH}).");
        }

        _width = rawW;
        _height = absH;
        _bottomUp = bottomUp;

        GetSystemInfo(out SYSTEM_INFO sysInfo);
        uint gran = sysInfo.dwAllocationGranularity == 0 ? 65536u : sysInfo.dwAllocationGranularity;
        uint pixelOffset = ((56u + gran - 1u) / gran) * gran;

        _mappedPixels = MapViewOfFile(_vmmsMapping, FileMapRead, 0, pixelOffset, (nuint)pixelBytes);
        if (_mappedPixels == null)
        {
            int err = Marshal.GetLastWin32Error();
            StopMapping();
            throw new HvRdpProtocolException(HvRdpErrorCode.FbrSharedMemoryFailed, $"MapViewOfFile(pixels) failed (Win32 error {err}).");
        }

        uint initialStatus = CaptureFrameCore(
            _compositor,
            _channelStopEvent,
            _sessionStopEvent,
            _vmmsMutex,
            _mappedHeader,
            _mappedPixels,
            _width,
            _height,
            _bottomUp,
            firstFrame: true,
            out bool copied);

        if (initialStatus != ErrorSuccess || !copied)
        {
            StopMapping();
            throw new HvRdpProtocolException(HvRdpErrorCode.FbrSharedMemoryFailed, $"Initial FBR frame capture failed (status={initialStatus}).");
        }

        _notifyFrameReady();

        _waitThread = new Thread(FrameEventLoop)
        {
            IsBackground = true,
            Name = "HvRDP.FbrEventWait",
        };
        _waitThread.Start();

        ReadOnlySpan<byte> ack = [9, 0, 0, 0, 3, 0, 0, 0, 0];
        _sendDvc?.Invoke(ack);
    }

    public void OnClose()
    {
        StopMapping();
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        StopMapping();
        if (_channelStopEvent != 0)
        {
            _ = CloseHandle(_channelStopEvent);
            _channelStopEvent = 0;
        }
    }

    internal static bool TryBuildFbrObjectName(ReadOnlySpan<byte> pdu, uint offset, uint byteLength, out string fullObjectName)
    {
        fullObjectName = string.Empty;
        if (byteLength != 72u || offset > (uint)pdu.Length || byteLength > (uint)pdu.Length - offset)
            return false;

        ReadOnlySpan<byte> guidBytes = pdu.Slice((int)offset, 72);
        Span<char> chars = stackalloc char[GlobalFbrObjectPrefix.Length + 36];
        GlobalFbrObjectPrefix.AsSpan().CopyTo(chars);

        for (int i = 0; i < 36; i++)
        {
            char ch = (char)BinaryPrimitives.ReadUInt16LittleEndian(guidBytes.Slice(i * 2, 2));
            if (i is 8 or 13 or 18 or 23)
            {
                if (ch != '-')
                    return false;
            }
            else if (!char.IsAsciiHexDigit(ch))
            {
                return false;
            }

            chars[GlobalFbrObjectPrefix.Length + i] = ch;
        }

        fullObjectName = new string(chars);
        return true;
    }

    internal static uint CaptureSingleFrameForTest(
        FrameCompositor compositor,
        nint channelStopEvent,
        nint sessionStopEvent,
        nint mutexHandle,
        byte* header,
        byte* pixels,
        int width,
        int height,
        bool bottomUp,
        bool firstFrame,
        out bool copied)
        => CaptureFrameCore(compositor, channelStopEvent, sessionStopEvent, mutexHandle, header, pixels, width, height, bottomUp, firstFrame, out copied);

    private static uint CaptureFrameCore(
        FrameCompositor compositor,
        nint channelStopEvent,
        nint sessionStopEvent,
        nint mutexHandle,
        byte* header,
        byte* pixels,
        int width,
        int height,
        bool bottomUp,
        bool firstFrame,
        out bool copied)
    {
        copied = false;

        // STRICT LOCK ORDER: reserve local FrameCompositor pending slot BEFORE acquiring VMMS's shared-memory mutex.
        // Zero allocations or local lock acquisitions happen while mutexHandle is held.
        if (!compositor.TryBeginReservation(width, height, out bool compositorNeedsFull))
            return ErrorNotEnoughMemory;

        bool needsFull = firstFrame || compositorNeedsFull;
        nint* waits = stackalloc nint[3] { channelStopEvent, sessionStopEvent, mutexHandle };
        uint wait = WaitForMultipleObjects(3, waits, false, InfiniteTimeout);
        if (wait == WaitObject0 || wait == WaitObject0 + 1)
        {
            compositor.CancelReservation();
            return ErrorCancelled;
        }
        if (wait != WaitObject0 + 2 && wait != WaitAbandoned0 + 2)
        {
            int err = Marshal.GetLastWin32Error();
            compositor.CancelReservation();
            return err != 0 ? (uint)err : ErrorInvalidData;
        }

        int expectedBiHeight = bottomUp ? height : -height;
        bool valid =
            ReadUInt32(header + 16) == 40u &&
            ReadInt32(header + 20) == width &&
            ReadInt32(header + 24) == expectedBiHeight &&
            ReadUInt16(header + 28) == 1 &&
            ReadUInt16(header + 30) == 32 &&
            ReadUInt32(header + 32) == 0u;

        int left = ReadInt32(header);
        int top = ReadInt32(header + 4);
        int right = ReadInt32(header + 8);
        int bottom = ReadInt32(header + 12);
        bool hasDirty = right > left && bottom > top;

        if (hasDirty)
            valid = valid && left >= 0 && top >= 0 && right <= width && bottom <= height;

        int copyLeft = needsFull ? 0 : left;
        int copyTop = needsFull ? 0 : top;
        int copyRight = needsFull ? width : right;
        int copyBottom = needsFull ? height : bottom;

        if (valid && (firstFrame || hasDirty))
        {
            var rect = new HvRdpRect(copyLeft, copyTop, copyRight, copyBottom);
            valid = compositor.WriteReservedRegions(
                pixels,
                width,
                height,
                width * 4,
                bottomUp,
                new ReadOnlySpan<HvRdpRect>(in rect),
                forceFull: needsFull);

            if (valid)
            {
                NativeMemory.Clear(header, 16);
                copied = true;
            }
        }

        if (!ReleaseMutex(mutexHandle))
        {
            int err = Marshal.GetLastWin32Error();
            compositor.CancelReservation();
            return err != 0 ? (uint)err : ErrorInvalidData;
        }

        if (copied)
            compositor.CommitReservation();
        else
            compositor.CancelReservation();

        return valid ? ErrorSuccess : ErrorInvalidData;
    }

    private void FrameEventLoop()
    {
        nint* waits = stackalloc nint[3] { _channelStopEvent, _sessionStopEvent, _vmmsEvent };
        while (true)
        {
            uint wake = WaitForMultipleObjects(3, waits, false, InfiniteTimeout);
            if (wake == WaitObject0 || wake == WaitObject0 + 1)
                break;

            if (wake != WaitObject0 + 2)
            {
                int err = Marshal.GetLastWin32Error();
                _notifyFatalError(new HvRdpProtocolException(
                    HvRdpErrorCode.FbrSharedMemoryFailed,
                    $"WaitForMultipleObjects on FBR event failed (Win32 error {err})."));
                break;
            }

            uint status = CaptureFrameCore(
                _compositor,
                _channelStopEvent,
                _sessionStopEvent,
                _vmmsMutex,
                _mappedHeader,
                _mappedPixels,
                _width,
                _height,
                _bottomUp,
                firstFrame: false,
                out bool copied);

            if (status == ErrorCancelled)
                break;

            if (status != ErrorSuccess)
            {
                _notifyFatalError(new HvRdpProtocolException(
                    HvRdpErrorCode.FbrSharedMemoryFailed,
                    $"Incremental FBR capture failed with status {status}."));
                break;
            }

            if (copied)
                _notifyFrameReady();
        }
    }

    private void StopMapping()
    {
        if (_channelStopEvent != 0)
            _ = SetEvent(_channelStopEvent);

        if (_waitThread is not null)
        {
            if (Thread.CurrentThread != _waitThread)
                _waitThread.Join();
            _waitThread = null;
        }

        if (_mappedPixels != null)
        {
            _ = UnmapViewOfFile(_mappedPixels);
            _mappedPixels = null;
        }

        if (_mappedHeader != null)
        {
            _ = UnmapViewOfFile(_mappedHeader);
            _mappedHeader = null;
        }

        if (_vmmsMapping != 0)
        {
            _ = CloseHandle(_vmmsMapping);
            _vmmsMapping = 0;
        }

        if (_vmmsMutex != 0)
        {
            _ = CloseHandle(_vmmsMutex);
            _vmmsMutex = 0;
        }

        if (_vmmsEvent != 0)
        {
            _ = CloseHandle(_vmmsEvent);
            _vmmsEvent = 0;
        }
    }

    private static byte[] BuildLogonSidHelloPdu()
    {
        if (!OpenProcessToken(GetCurrentProcess(), TokenQuery, out nint hToken) || hToken == 0)
        {
            int err = Marshal.GetLastWin32Error();
            throw new HvRdpProtocolException(HvRdpErrorCode.FbrSharedMemoryFailed, $"OpenProcessToken(TOKEN_QUERY) failed (Win32 error {err}).");
        }

        try
        {
            _ = GetTokenInformation(hToken, TokenGroupsInfoClass, null, 0, out uint needed);
            if (needed == 0 || needed > 1024 * 1024)
                throw new HvRdpProtocolException(HvRdpErrorCode.FbrSharedMemoryFailed, "GetTokenInformation(TokenGroups) returned invalid size.");

            byte[] buf = new byte[needed];
            fixed (byte* pBuf = buf)
            {
                if (!GetTokenInformation(hToken, TokenGroupsInfoClass, pBuf, needed, out _))
                {
                    int err = Marshal.GetLastWin32Error();
                    throw new HvRdpProtocolException(HvRdpErrorCode.FbrSharedMemoryFailed, $"GetTokenInformation(TokenGroups) failed (Win32 error {err}).");
                }

                uint groupCount = *(uint*)pBuf;
                // TOKEN_GROUPS: DWORD GroupCount followed by pointer-aligned SID_AND_ATTRIBUTES[]
                int arrayOffset = IntPtr.Size;
                var groups = (SID_AND_ATTRIBUTES*)(pBuf + arrayOffset);
                long maxPossible = (buf.Length - arrayOffset) / sizeof(SID_AND_ATTRIBUTES);
                if (groupCount > maxPossible)
                    groupCount = (uint)maxPossible;

                for (uint i = 0; i < groupCount; i++)
                {
                    if ((groups[i].Attributes & SeGroupLogonId) == SeGroupLogonId &&
                        groups[i].Sid != 0 &&
                        IsValidSid(groups[i].Sid))
                    {
                        uint sidLen = GetLengthSid(groups[i].Sid);
                        if (sidLen is 0 or > SecurityMaxSidSize)
                            break;

                        uint totalLen = 14u + sidLen;
                        byte[] hello = new byte[totalLen];
                        BinaryPrimitives.WriteUInt32LittleEndian(hello.AsSpan(0, 4), totalLen);
                        BinaryPrimitives.WriteUInt32LittleEndian(hello.AsSpan(4, 4), 1u); // msgType = 1 (Hello)
                        hello[8] = 0;
                        BinaryPrimitives.WriteUInt32LittleEndian(hello.AsSpan(9, 4), sidLen);
                        new ReadOnlySpan<byte>((void*)groups[i].Sid, (int)sidLen).CopyTo(hello.AsSpan(13));
                        hello[13 + (int)sidLen] = 0;
                        return hello;
                    }
                }
            }

            throw new HvRdpProtocolException(HvRdpErrorCode.FbrSharedMemoryFailed, "Current process token does not contain a valid SE_GROUP_LOGON_ID SID.");
        }
        finally
        {
            _ = CloseHandle(hToken);
        }
    }

    private static ushort ReadUInt16(byte* ptr) => BinaryPrimitives.ReadUInt16LittleEndian(new ReadOnlySpan<byte>(ptr, 2));
    private static uint ReadUInt32(byte* ptr) => BinaryPrimitives.ReadUInt32LittleEndian(new ReadOnlySpan<byte>(ptr, 4));
    private static int ReadInt32(byte* ptr) => BinaryPrimitives.ReadInt32LittleEndian(new ReadOnlySpan<byte>(ptr, 4));
}

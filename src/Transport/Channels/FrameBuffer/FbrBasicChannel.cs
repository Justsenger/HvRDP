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
internal sealed unsafe partial class FbrBasicChannel : ISingleInstanceChannel, IDynamicChannelInstance, IDisposable
{
    public const string FbrChannelName = "Microsoft::Windows::RDS::Frame_Buffer::Control::v08.01";
    private const string GlobalFbrObjectPrefix = @"Global\Microsoft::Windows::RDS::FBR-";

    private const uint TokenQuery = 0x0008;
    private const int TokenUserInfoClass = 1;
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

    private readonly FrameCompositor _compositor;
    private readonly nint _sessionStopEvent;
    private readonly Action _notifyFrameReady;
    private readonly Action<HvRdpProtocolException> _notifyFatalError;

    private readonly EventWaitHandle _channelStop = new(false, EventResetMode.ManualReset);
    // StopMapping joins the only native waiter before either stop event is released.
    private nint ChannelStopHandle => _channelStop.SafeWaitHandle.DangerousGetHandle();
    private nint _vmmsEvent;
    private nint _vmmsMutex;
    private nint _vmmsMapping;
    private byte* _mappedHeader;
    private byte* _mappedPixels;
    private int _width;
    private int _height;
    private bool _bottomUp;
    private readonly object _stopGate = new();
    private long _openGeneration;
    private Thread? _activeWaitThread;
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
        long gen;
        lock (_stopGate)
        {
            _channelStop.Reset();
            gen = ++_openGeneration;
        }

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

        nint* waits = stackalloc nint[3] { ChannelStopHandle, _sessionStopEvent, _vmmsMutex };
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
            ChannelStopHandle,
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

        lock (_stopGate)
        {
            if (_disposed || Volatile.Read(ref _openGeneration) != gen || _vmmsEvent == 0)
                return;

            var worker = new Thread(() => FrameEventLoop(gen))
            {
                IsBackground = true,
                Name = "HvRDP.FbrEventWait",
            };
            _waitThread = _activeWaitThread = worker;
            worker.Start();
        }

        ReadOnlySpan<byte> ack = [9, 0, 0, 0, 3, 0, 0, 0, 0];
        _sendDvc?.Invoke(ack);
    }

    public void OnClose()
    {
        _sendDvc = null;
        if (!_disposed) StopMapping();
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        _sendDvc = null;
        try { StopMapping(); }
        finally { _channelStop.Dispose(); }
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

    private static byte[] BuildLogonSidHelloPdu()
    {
        if (!OpenProcessToken(GetCurrentProcess(), TokenQuery, out nint hToken) || hToken == 0)
        {
            int err = Marshal.GetLastWin32Error();
            throw new HvRdpProtocolException(HvRdpErrorCode.FbrSharedMemoryFailed, $"OpenProcessToken(TOKEN_QUERY) failed (Win32 error {err}).");
        }

        try
        {
            return BuildClientSidHelloPduFromToken(hToken, includeLogonSid: true);
        }
        finally
        {
            _ = CloseHandle(hToken);
        }
    }

    internal static byte[] BuildClientSidHelloPduFromToken(nint hToken, bool includeLogonSid)
    {
        // Interactive user sessions have a SE_GROUP_LOGON_ID SID (S-1-5-5-x-y).
        // Non-interactive Session 0 services (such as LocalSystem / SYSTEM_LUID 0x3e7) do not carry
        // SE_GROUP_LOGON_ID in TokenGroups; rdpcore.dll (CRdpFbrProtocol::HandleClientHello &
        // CFbrProcessor::AddSidToObjectsSecurityDescriptor) only validates IsValidSid and grants the
        // submitted SID an ACE on the Global\Microsoft::Windows::RDS::FBR-<guid> objects, so falling
        // back to TokenUser (e.g., S-1-5-18) enables Basic Session video under Windows Services.
        if (includeLogonSid && TryReadLogonSid(hToken, out byte[] logonSid))
            return BuildHelloPduFromSid(logonSid);

        if (TryReadTokenUserSid(hToken, out byte[] userSid))
            return BuildHelloPduFromSid(userSid);

        throw new HvRdpProtocolException(HvRdpErrorCode.FbrSharedMemoryFailed,
            "Current process token does not contain a valid SE_GROUP_LOGON_ID or TokenUser SID.");
    }

    internal static byte[] BuildHelloPduFromSid(ReadOnlySpan<byte> sidBytes)
    {
        if (sidBytes.Length is 0 or > SecurityMaxSidSize)
            throw new HvRdpProtocolException(HvRdpErrorCode.FbrSharedMemoryFailed, $"Invalid SID length {sidBytes.Length} for FBR Hello PDU.");

        uint sidLen = (uint)sidBytes.Length;
        uint totalLen = 14u + sidLen;
        byte[] hello = new byte[totalLen];
        BinaryPrimitives.WriteUInt32LittleEndian(hello.AsSpan(0, 4), totalLen);
        BinaryPrimitives.WriteUInt32LittleEndian(hello.AsSpan(4, 4), 1u); // msgType = 1 (Hello)
        hello[8] = 0;
        BinaryPrimitives.WriteUInt32LittleEndian(hello.AsSpan(9, 4), sidLen);
        sidBytes.CopyTo(hello.AsSpan(13));
        hello[13 + (int)sidLen] = 0;
        return hello;
    }

    private static bool TryReadLogonSid(nint hToken, out byte[] sidBytes)
    {
        sidBytes = [];
        _ = GetTokenInformation(hToken, TokenGroupsInfoClass, null, 0, out uint needed);
        if (needed == 0 || needed > 1024 * 1024)
            return false;

        byte[] buf = new byte[needed];
        fixed (byte* pBuf = buf)
        {
            if (!GetTokenInformation(hToken, TokenGroupsInfoClass, pBuf, needed, out _))
                return false;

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

                    sidBytes = new ReadOnlySpan<byte>((void*)groups[i].Sid, (int)sidLen).ToArray();
                    return true;
                }
            }
        }

        return false;
    }

    private static bool TryReadTokenUserSid(nint hToken, out byte[] sidBytes)
    {
        sidBytes = [];
        _ = GetTokenInformation(hToken, TokenUserInfoClass, null, 0, out uint needed);
        if (needed < (uint)sizeof(SID_AND_ATTRIBUTES) || needed > 64 * 1024)
            return false;

        byte[] buf = new byte[needed];
        fixed (byte* pBuf = buf)
        {
            if (!GetTokenInformation(hToken, TokenUserInfoClass, pBuf, needed, out _))
                return false;

            var user = (SID_AND_ATTRIBUTES*)pBuf;
            if (user->Sid == 0 || !IsValidSid(user->Sid))
                return false;

            uint sidLen = GetLengthSid(user->Sid);
            if (sidLen is 0 or > SecurityMaxSidSize)
                return false;

            sidBytes = new ReadOnlySpan<byte>((void*)user->Sid, (int)sidLen).ToArray();
            return true;
        }
    }

    private static ushort ReadUInt16(byte* ptr) => BinaryPrimitives.ReadUInt16LittleEndian(new ReadOnlySpan<byte>(ptr, 2));
    private static uint ReadUInt32(byte* ptr) => BinaryPrimitives.ReadUInt32LittleEndian(new ReadOnlySpan<byte>(ptr, 4));
    private static int ReadInt32(byte* ptr) => BinaryPrimitives.ReadInt32LittleEndian(new ReadOnlySpan<byte>(ptr, 4));
}

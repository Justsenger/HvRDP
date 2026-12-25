using System.Buffers.Binary;
using System.Net;
using System.Runtime.InteropServices;

namespace HvRDP.Transport;

/// <summary>
/// Hard-locks outbound connections to local <c>%SystemRoot%\System32\vmms.exe</c> on <c>127.0.0.1:2179</c>.
/// Verifies SCM service PID, executable image path, listener ownership, and established 4-tuple peer PID
/// before TLS or SSPI authentication begins.
/// </summary>
internal static unsafe partial class VmmsPeerVerifier
{
    private const uint ScManagerConnect = 0x0001;
    private const uint ServiceQueryStatus = 0x0004;
    private const uint ScStatusProcessInfo = 0;
    private const uint ServiceRunning = 0x00000004;
    private const uint ProcessQueryLimitedInformation = 0x1000;

    private const uint AfInet = 2;
    private const uint AfInet6 = 23;
    private const int TcpTableOwnerPidListener = 3;
    private const int TcpTableOwnerPidAll = 5;
    private const uint MibTcpStateEstab = 5;
    private const uint ErrorInsufficientBuffer = 122;

    // 127.0.0.1 in network byte order stored in uint32 little-endian: 0x0100007F
    private const uint LoopbackIpv4NetworkOrder = 0x0100007Fu;

    [StructLayout(LayoutKind.Sequential)]
    private struct SERVICE_STATUS_PROCESS
    {
        public uint dwServiceType;
        public uint dwCurrentState;
        public uint dwControlsAccepted;
        public uint dwWin32ExitCode;
        public uint dwServiceSpecificExitCode;
        public uint dwCheckPoint;
        public uint dwWaitHint;
        public uint dwProcessId;
        public uint dwServiceFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MIB_TCPROW_OWNER_PID
    {
        public uint dwState;
        public uint dwLocalAddr;
        public uint dwLocalPort;
        public uint dwRemoteAddr;
        public uint dwRemotePort;
        public uint dwOwningPid;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MIB_TCP6ROW_OWNER_PID
    {
        public fixed byte ucLocalAddr[16];
        public uint dwLocalScopeId;
        public uint dwLocalPort;
        public fixed byte ucRemoteAddr[16];
        public uint dwRemoteScopeId;
        public uint dwRemotePort;
        public uint dwState;
        public uint dwOwningPid;
    }

    [LibraryImport("advapi32.dll", EntryPoint = "OpenSCManagerW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial nint OpenSCManagerW(string? lpMachineName, string? lpDatabaseName, uint dwDesiredAccess);

    [LibraryImport("advapi32.dll", EntryPoint = "OpenServiceW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial nint OpenServiceW(nint hSCManager, string lpServiceName, uint dwDesiredAccess);

    [LibraryImport("advapi32.dll", EntryPoint = "QueryServiceStatusEx", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool QueryServiceStatusEx(
        nint hService,
        uint infoLevel,
        void* lpBuffer,
        uint cbBufSize,
        out uint pcbBytesNeeded);

    [LibraryImport("advapi32.dll", EntryPoint = "CloseServiceHandle", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseServiceHandle(nint hSCObject);

    [LibraryImport("kernel32.dll", EntryPoint = "OpenProcess", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial nint OpenProcess(uint dwDesiredAccess, [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle, uint dwProcessId);

    [LibraryImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool QueryFullProcessImageNameW(nint hProcess, uint dwFlags, char* lpExeName, ref uint lpdwSize);

    [LibraryImport("kernel32.dll", EntryPoint = "CloseHandle", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint hObject);

    [LibraryImport("iphlpapi.dll", EntryPoint = "GetExtendedTcpTable")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial uint GetExtendedTcpTable(
        void* pTcpTable,
        ref uint pdwSize,
        [MarshalAs(UnmanagedType.Bool)] bool bOrder,
        uint ulAf,
        int tableClass,
        uint reserved);

    public static uint GetActiveVmmsServicePid()
    {
        nint scm = OpenSCManagerW(null, null, ScManagerConnect);
        if (scm == 0)
        {
            int err = Marshal.GetLastWin32Error();
            throw new HvRdpProtocolException(
                HvRdpErrorCode.VmmsVerificationFailed,
                $"OpenSCManagerW failed with Win32 error {err}.");
        }

        try
        {
            nint svc = OpenServiceW(scm, "vmms", ServiceQueryStatus);
            if (svc == 0)
            {
                int err = Marshal.GetLastWin32Error();
                throw new HvRdpProtocolException(
                    HvRdpErrorCode.VmmsVerificationFailed,
                    $"Hyper-V Virtual Machine Management service ('vmms') could not be opened (Win32 error {err}).");
            }

            try
            {
                SERVICE_STATUS_PROCESS status = default;
                if (!QueryServiceStatusEx(svc, ScStatusProcessInfo, &status, (uint)sizeof(SERVICE_STATUS_PROCESS), out _))
                {
                    int err = Marshal.GetLastWin32Error();
                    throw new HvRdpProtocolException(
                        HvRdpErrorCode.VmmsVerificationFailed,
                        $"QueryServiceStatusEx('vmms') failed with Win32 error {err}.");
                }

                if (status.dwCurrentState != ServiceRunning || status.dwProcessId == 0)
                {
                    throw new HvRdpProtocolException(
                        HvRdpErrorCode.VmmsVerificationFailed,
                        $"Hyper-V 'vmms' service is not running (state={status.dwCurrentState}, pid={status.dwProcessId}).");
                }

                VerifyProcessIsSystemVmms(status.dwProcessId);
                return status.dwProcessId;
            }
            finally
            {
                _ = CloseServiceHandle(svc);
            }
        }
        finally
        {
            _ = CloseServiceHandle(scm);
        }
    }

    public static void VerifyProcessIsSystemVmms(uint pid)
    {
        nint hProc = OpenProcess(ProcessQueryLimitedInformation, false, pid);
        if (hProc == 0)
        {
            int err = Marshal.GetLastWin32Error();
            throw new HvRdpProtocolException(
                HvRdpErrorCode.VmmsVerificationFailed,
                $"OpenProcess(pid={pid}) failed during VMMS image verification (Win32 error {err}).");
        }

        try
        {
            char* pathBuf = stackalloc char[1024];
            uint charCount = 1024;
            if (!QueryFullProcessImageNameW(hProc, 0, pathBuf, ref charCount) || charCount == 0)
            {
                int err = Marshal.GetLastWin32Error();
                throw new HvRdpProtocolException(
                    HvRdpErrorCode.VmmsVerificationFailed,
                    $"QueryFullProcessImageNameW(pid={pid}) failed (Win32 error {err}).");
            }

            string actualPath = new string(pathBuf, 0, (int)charCount);
            string expectedPath = Path.Combine(Environment.SystemDirectory, "vmms.exe");
            if (!string.Equals(Path.GetFullPath(actualPath), Path.GetFullPath(expectedPath), StringComparison.OrdinalIgnoreCase))
            {
                throw new HvRdpProtocolException(
                    HvRdpErrorCode.VmmsVerificationFailed,
                    $"Process {pid} image '{actualPath}' does not match '{expectedPath}'.");
            }
        }
        finally
        {
            _ = CloseHandle(hProc);
        }
    }

    public static uint VerifyVmmsServiceAndListener()
    {
        uint vmmsPid = GetActiveVmmsServicePid();
        ushort targetNetPort = PortToNetworkOrder(HvRdpLimits.VmConnectPort);

        bool foundListener = HasIpv4ListenerOwnedByPid(targetNetPort, vmmsPid) ||
                             HasIpv6ListenerOwnedByPid(targetNetPort, vmmsPid);

        if (!foundListener)
        {
            throw new HvRdpProtocolException(
                HvRdpErrorCode.VmmsVerificationFailed,
                $"Port {HvRdpLimits.VmConnectPort} is not owned by system vmms.exe (PID {vmmsPid}).");
        }

        return vmmsPid;
    }

    public static void VerifyEstablishedLoopbackPeer(int localPort, uint expectedVmmsPid)
    {
        if (localPort is <= 0 or > ushort.MaxValue)
        {
            throw new HvRdpProtocolException(
                HvRdpErrorCode.VmmsVerificationFailed,
                $"Invalid local TCP port {localPort}.");
        }

        VerifyProcessIsSystemVmms(expectedVmmsPid);
        VerifySnapshots(localPort, expectedVmmsPid, static () => ReadTcpTable(AfInet, TcpTableOwnerPidAll));
        VerifyProcessIsSystemVmms(expectedVmmsPid);
    }

    internal static void VerifySnapshots(int localPort, uint expectedVmmsPid, Func<byte[]> readTable)
    {
        // The two loopback endpoints can become visible in different TCP table snapshots.
        // Never combine rows across snapshots or retry a conflicting owner.
        for (int attempt = 0; ; attempt++)
        {
            var (client, server) = InspectPair(readTable(), localPort, expectedVmmsPid);
            if (client && server)
                return;
            if (!client || attempt == 3)
                throw new HvRdpProtocolException(
                    HvRdpErrorCode.VmmsVerificationFailed,
                    $"Established loopback socket (127.0.0.1:{localPort} <-> 127.0.0.1:{HvRdpLimits.VmConnectPort}) peer verification failed (clientFound={client}, vmmsFound={server}, expectedPid={expectedVmmsPid}).");
            if (attempt == 0)
                Thread.Yield();
            else
                Thread.Sleep(1);
        }
    }

    private static (bool Client, bool Server) InspectPair(byte[] table, int localPort, uint expectedVmmsPid)
    {
        uint selfPid = (uint)Environment.ProcessId;
        ushort localNetPort = PortToNetworkOrder(localPort);
        ushort vmmsNetPort = PortToNetworkOrder(HvRdpLimits.VmConnectPort);

        if (table.Length < sizeof(uint))
        {
            throw new HvRdpProtocolException(
                HvRdpErrorCode.VmmsVerificationFailed,
                "IPv4 TCP owner table is empty.");
        }

        bool foundClientSide = false;
        bool foundVmmsSide = false;

        fixed (byte* pTable = table)
        {
            uint numEntries = *(uint*)pTable;
            long maxEntries = (table.Length - sizeof(uint)) / sizeof(MIB_TCPROW_OWNER_PID);
            if (numEntries > maxEntries)
                throw new HvRdpProtocolException(HvRdpErrorCode.VmmsVerificationFailed,
                    "Truncated IPv4 TCP owner table.");

            var rows = (MIB_TCPROW_OWNER_PID*)(pTable + sizeof(uint));
            for (uint i = 0; i < numEntries; i++)
            {
                ref readonly MIB_TCPROW_OWNER_PID row = ref rows[i];
                if (row.dwState != MibTcpStateEstab)
                    continue;
                if (row.dwLocalAddr != LoopbackIpv4NetworkOrder || row.dwRemoteAddr != LoopbackIpv4NetworkOrder)
                    continue;

                ushort rowLocalPort = (ushort)(row.dwLocalPort & 0xFFFFu);
                ushort rowRemotePort = (ushort)(row.dwRemotePort & 0xFFFFu);

                if (rowLocalPort == localNetPort && rowRemotePort == vmmsNetPort)
                {
                    if (row.dwOwningPid != selfPid)
                        throw new HvRdpProtocolException(HvRdpErrorCode.VmmsVerificationFailed, "Unexpected client owner.");
                    foundClientSide = true;
                }
                else if (rowLocalPort == vmmsNetPort && rowRemotePort == localNetPort)
                {
                    if (row.dwOwningPid != expectedVmmsPid)
                        throw new HvRdpProtocolException(HvRdpErrorCode.VmmsVerificationFailed, "Unexpected VMMS owner.");
                    foundVmmsSide = true;
                }
            }
        }

        return (foundClientSide, foundVmmsSide);
    }

    internal static ushort PortToNetworkOrder(int port)
    {
        Span<byte> buf = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(buf, (ushort)port);
        return BinaryPrimitives.ReadUInt16LittleEndian(buf);
    }

    private static bool HasIpv4ListenerOwnedByPid(ushort targetNetPort, uint expectedPid)
    {
        byte[] table = ReadTcpTable(AfInet, TcpTableOwnerPidListener);
        if (table.Length < sizeof(uint))
            return false;

        fixed (byte* pTable = table)
        {
            uint numEntries = *(uint*)pTable;
            long maxEntries = (table.Length - sizeof(uint)) / sizeof(MIB_TCPROW_OWNER_PID);
            if (numEntries > maxEntries)
                numEntries = (uint)maxEntries;

            var rows = (MIB_TCPROW_OWNER_PID*)(pTable + sizeof(uint));
            for (uint i = 0; i < numEntries; i++)
            {
                ref readonly MIB_TCPROW_OWNER_PID row = ref rows[i];
                ushort rowPort = (ushort)(row.dwLocalPort & 0xFFFFu);
                if (rowPort != targetNetPort)
                    continue;
                if (row.dwLocalAddr is not (0u or LoopbackIpv4NetworkOrder))
                    continue;
                if (row.dwOwningPid != expectedPid)
                    return false;
                return true;
            }
        }

        return false;
    }

    private static bool HasIpv6ListenerOwnedByPid(ushort targetNetPort, uint expectedPid)
    {
        byte[] table = ReadTcpTable(AfInet6, TcpTableOwnerPidListener);
        if (table.Length < sizeof(uint))
            return false;

        fixed (byte* pTable = table)
        {
            uint numEntries = *(uint*)pTable;
            long maxEntries = (table.Length - sizeof(uint)) / sizeof(MIB_TCP6ROW_OWNER_PID);
            if (numEntries > maxEntries)
                numEntries = (uint)maxEntries;

            var rows = (MIB_TCP6ROW_OWNER_PID*)(pTable + sizeof(uint));
            for (uint i = 0; i < numEntries; i++)
            {
                ref readonly MIB_TCP6ROW_OWNER_PID row = ref rows[i];
                ushort rowPort = (ushort)(row.dwLocalPort & 0xFFFFu);
                if (rowPort != targetNetPort)
                    continue;
                if (row.dwOwningPid == expectedPid)
                    return true;
            }
        }

        return false;
    }

    private static byte[] ReadTcpTable(uint addressFamily, int tableClass)
    {
        uint size = 0;
        uint status = GetExtendedTcpTable(null, ref size, false, addressFamily, tableClass, 0);
        if (status != ErrorInsufficientBuffer || size == 0)
            return [];

        for (int attempt = 0; attempt < 4; attempt++)
        {
            uint allocSize = size + 1024u;
            byte[] buffer = new byte[allocSize];
            fixed (byte* pBuf = buffer)
            {
                uint actual = allocSize;
                status = GetExtendedTcpTable(pBuf, ref actual, false, addressFamily, tableClass, 0);
                if (status == 0)
                    return buffer;
                if (status != ErrorInsufficientBuffer)
                    return [];
                size = actual;
            }
        }

        return [];
    }
}

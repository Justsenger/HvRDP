using System.Runtime.InteropServices;

namespace HvRDP.Security;

internal sealed unsafe partial class CredSspClient
{
    [StructLayout(LayoutKind.Sequential)]
    private struct SecHandle
    {
        public nint dwLower;
        public nint dwUpper;
        public readonly bool IsZero => dwLower == 0 && dwUpper == 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SecBuffer
    {
        public uint cbBuffer;
        public uint BufferType;
        public nint pvBuffer;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SecBufferDesc
    {
        public uint ulVersion;
        public uint cBuffers;
        public SecBuffer* pBuffers;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SecPkgContext_Sizes
    {
        public uint cbMaxToken;
        public uint cbMaxSignature;
        public uint cbBlockSize;
        public uint cbSecurityTrailer;
    }

    [LibraryImport("secur32.dll", EntryPoint = "AcquireCredentialsHandleW", StringMarshalling = StringMarshalling.Utf16)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int AcquireCredentialsHandleW(
        string? pszPrincipal,
        string pszPackage,
        uint fCredentialUse,
        void* pvLogonId,
        void* pAuthData,
        void* pGetKeyFn,
        void* pvGetKeyArgument,
        out SecHandle phCredential,
        out long ptsExpiry);

    [LibraryImport("secur32.dll", EntryPoint = "InitializeSecurityContextW", StringMarshalling = StringMarshalling.Utf16)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int InitializeSecurityContextW(
        ref SecHandle phCredential,
        SecHandle* phContext,
        string pszTargetName,
        uint fContextReq,
        uint reserved1,
        uint targetDataRep,
        SecBufferDesc* pInput,
        uint reserved2,
        out SecHandle phNewContext,
        SecBufferDesc* pOutput,
        out uint pfContextAttr,
        out long ptsExpiry);

    [LibraryImport("secur32.dll", EntryPoint = "QueryContextAttributesW")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int QueryContextAttributesW(
        ref SecHandle phContext,
        uint ulAttribute,
        void* pBuffer);

    [LibraryImport("secur32.dll", EntryPoint = "EncryptMessage")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int EncryptMessage(
        ref SecHandle phContext,
        uint fQOP,
        SecBufferDesc* pMessage,
        uint messageSeqNo);

    [LibraryImport("secur32.dll", EntryPoint = "DecryptMessage")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int DecryptMessage(
        ref SecHandle phContext,
        SecBufferDesc* pMessage,
        uint messageSeqNo,
        out uint pfQOP);

    [LibraryImport("secur32.dll", EntryPoint = "FreeContextBuffer")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int FreeContextBuffer(nint pvContextBuffer);

    [LibraryImport("secur32.dll", EntryPoint = "DeleteSecurityContext")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int DeleteSecurityContext(ref SecHandle phContext);

    [LibraryImport("secur32.dll", EntryPoint = "FreeCredentialsHandle")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int FreeCredentialsHandle(ref SecHandle phCredential);
}

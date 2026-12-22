# HvRDP

**HvRDP** is a standalone, zero-dependency, 100% pure C# (`.NET 11` NativeAOT-first) local Hyper-V console RDP & hardware graphics engine for Windows (`Basic Session FBR` + `Enhanced Session VMBus RDP`).

## Core Invariants

1. **Strict Local Hyper-V VMMS Boundary**: Hard-locked to `127.0.0.1:2179` with mandatory peer process verification (`%SystemRoot%\System32\vmms.exe` via `GetExtendedTcpTable` + SCM/ImageName verification). Zero external IP/port inputs and zero guest credential delegation.
2. **100% NativeAOT & Trimming Compatible**: `<IsAotCompatible>true</IsAotCompatible>`, `<EnableTrimAnalyzer>true</EnableTrimAnalyzer>`, `<TreatWarningsAsErrors>true</TreatWarningsAsErrors>`, zero runtime reflection.
3. **Zero Third-Party Dependencies**: 0 external NuGet runtime packages and 0 bundled native DLLs. Built exclusively on `.NET 11` BCL (`Socket`, `SslStream`, `System.Security.Cryptography`, `System.Runtime.Intrinsics`) and Windows `System32` interfaces (`secur32.dll`, `iphlpapi.dll`, `kernel32.dll`, `advapi32.dll`, and dynamically loaded `d3d11.dll`, `dxgi.dll`, `mfplat.dll`).
4. **Sans-I/O Protocol & Untrusted-Guest Hardening**: Every protocol parser, channel state machine, ZGFX decompressor, and software codec (`RLE`, `Planar`, `NSCodec`, `ClearCodec`, `RFX Progressive`) operates over `ReadOnlySpan<byte>` with checked 64-bit geometry arithmetic and strict resource quotas.

## Build & Verify

```powershell
dotnet build HvRDP.slnx -c Release
dotnet test HvRDP.slnx -c Release
```

## License

MIT

# HvRDP

**HvRDP** is a standalone, MIT-licensed, **100% pure C#** (`.NET 11` / `net11.0-windows`, NativeAOT-ready, **0 third-party NuGet dependencies**, **0 external native `.dll`s**) local Hyper-V VMMS (`127.0.0.1:2179`) RDP protocol and Direct3D 11 hardware graphics engine supporting both **Basic Session (FBR)** and **Enhanced Session (VMBus RDP)**.

## Key Capabilities

- **Zero External Native Binaries**: Pure managed C# end-to-end — no `freerdp3.dll`, `winpr3.dll`, `OpenSSL`, or `FFmpeg` runtime packaging. Uses only built-in Windows inbox OS APIs (`SslStream`/SChannel, `secur32.dll` SSPI, `d3d11.dll`, `dxgi.dll`, and Windows Media Foundation inbox hardware MFTs).
- **Hardened VMMS Loopback Transport**:
  - Locked strictly to `127.0.0.1:2179` (`RDP_PRECONNECTION_PDU_V2`).
  - Verifies the peer socket PID via `GetExtendedTcpTable` and process image path `%SystemRoot%\System32\vmms.exe` via `QueryFullProcessImageNameW` **before** TLS/SSPI authentication to prevent local port-hijacking and NTLM/Kerberos reflection.
  - CredSSP v6 (`MS-CSSP`) with cryptographic SHA-256 `Client-To-Server` / `Server-To-Client` nonce + TLS `SubjectPublicKey` binding and **zero guest credential delegation** (empty X.224 Cookie and empty `Client Info PDU` credentials).
  - Supports Windows guests (`PROTOCOL_HYBRID`) and Linux `xrdp` guests over Hyper-V `hv_sock` (`PROTOCOL_SSL` nested TLS and `PROTOCOL_RDP` pure C# `StandardRdpSecurity` with 40/56/128-bit RC4, Salted MAC, and 4096-packet key rotation).
- **Basic Session (`EnhancedMode = false`)**:
  - Local shared-memory Frame Buffer Redirection (`Microsoft::Windows::RDS::Frame_Buffer::Control::v08.01`) unlocked via local `Terminal Server\InstanceID` with `OpenFileMappingW` + `MapViewOfFile` + incremental dirty-region blitting into a 4-slot 64-byte aligned unmanaged `FrameLeasePool`.
- **Enhanced Session (`EnhancedMode = true`)**:
  - Full `drdynvc` (`MS-RDPEDYC`), `ZGFX` (`MS-RDPEGFX` ring-dictionary decompression), and `rdpgfx` (`8.0` – `11.5`) pipeline across `FrameRate`, `Balanced`, and `Quality` modes.
  - Pure C# COM vtable Direct3D 11 compositor + background-MTA-probed DXGI hardware MFT decoder (`H.264 AVC420`, `AVC444 v1/v2`, `HEVC 4:2:0` with `CODECAPI_AVLowLatencyMode = 1` and trailing HEVC AUD injection for 0-frame B-reorder lag).
  - Zero-copy 4-slot `D3D11_RESOURCE_MISC_SHARED_NTHANDLE | SHARED_KEYEDMUTEX` GPU texture publishing (`SubscribeGpuFrames`) with on-demand `gpuAheadBox` lazy CPU readback (`CaptureFrame()` / `RequestCpu()`).
  - Pure C# SIMD (`Vector128`/`Vector256`) software codecs: Interleaved `RLE` (8/15/16/24-bpp), `RDP 6.0 Planar`, `NSCodec`, `ClearCodec` (3-layer residual/V-Bar/4000-slot glyph cache), and `RemoteFX` / `RFX Progressive` (`RLGR1`/`RLGR3`, 5/3 DWT, SRL/RAW bitplane upgrade, `Region16` L-shape tile clipping).
- **Dynamic Display, Clipboard & Bidirectional Audio**:
  - `disp` (`MS-RDPEDISP`): Even-width alignment (`width & ~1`), physical mm DPI estimation, `200 ms` drag-resize debounce, and `800 ms` post-resize transitional black-frame gate.
  - `cliprdr` (`MS-RDPECLIP`): Immediate 0-format `CB_FORMAT_LIST` upon `CB_MONITOR_READY`, `CF_UNICODETEXT` / `CF_DIB` / `HTML Format`, 3s `waitingListAck` un-wedge, 30s no-ID request quarantine, 64-bit streaming `FileGroupDescriptorW` + `FileContents` (`SIZE` & `RANGE`), strict relative-path traversal/ADS/Win32-device-name sanitizer, and `PasteCurrentFiles()`.
  - `rdpsnd` (`rdpsnd` + `AUDIO_PLAYBACK_DVC`) and `audin` (`AUDIO_INPUT`): `S16LE` & `F32LE` (`8000..96000 Hz`, `1..2` channels), 8-bit→16-bit PCM expansion, bounded drop-oldest queues, and cross-thread close drain barrier.

## Repository Layout

```text
HvRDP.slnx
src/
  HvRDP/                    # Zero-dependency NativeAOT-compatible core library
tools/
  HvRDP.CaptureTool/        # NativeAOT CLI for recording & inspecting .hvcap golden vectors
tests/
  HvRDP.UnitTests/          # L1 unit & selftest suite (< 4s)
  HvRDP.GoldenTests/        # L2 golden PDU -> SHA-256 zero-byte-error pixel parity suite
  HvRDP.FuzzTests/          # L3 1.25M+ adversarial malformed-packet fuzzing gate
  HvRDP.LiveHlkTests/       # L4 8-track live Hyper-V HLK regression & 100-round zero-leak stress
```

## Quick Start

```csharp
using HvRDP;

await using var session = new HvRdpSession(new HvRdpSessionOptions
{
    VmId = Guid.Parse("fee8fe15-b4c8-4dbe-bcbb-9e01cdf5618d"),
    EnhancedMode = true,
    Width = 1920,
    Height = 1080,
    DesktopScale = 125,
    Quality = HvRdpQualityMode.Balanced,
    RedirectClipboard = true,
    RedirectFileClipboard = true,
    RedirectAudioOutput = true,
    RedirectAudioInput = true,
});

using IDisposable gpuSub = session.SubscribeGpuFrames(() =>
{
    // Pull latest zero-copy shared NT handle D3D11 texture on UI/render thread
}, out IHvRdpGpuFrameReader gpuReader);

session.Start();
```

## Verification & NativeAOT Build

```powershell
# Run L1 + L2 + L3 offline verification suites
dotnet test --solution HvRDP.slnx -c Release -- --output detailed

# Run L4 8-Track Live Hyper-V HLK & 100-round zero-leak stress against a running VM
$env:HVRDP_LIVE_VM_ID = "<running-vm-guid>"
dotnet test --project tests/HvRDP.LiveHlkTests/HvRDP.LiveHlkTests.csproj -c Release -- --output detailed

# Publish standalone NativeAOT capture binary (0 trim/AOT warnings)
dotnet publish tools/HvRDP.CaptureTool/HvRDP.CaptureTool.csproj -c Release -r win-x64 /p:PublishAot=true

# Pack zero-dependency NuGet package
dotnet pack src/HvRDP/HvRDP.csproj -c Release
```

## License

MIT License. See [LICENSE](LICENSE).

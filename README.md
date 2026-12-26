# HvRDP

**English** | [简体中文](README_zh.md)

HvRDP is a `.NET 11` managed RDP client and Direct3D 11 graphics library for local Windows Hyper-V console connections. It connects to the host's `vmms.exe` console listener on `127.0.0.1:2179` and supports both Basic Session frame buffers and Enhanced Session graphics, dynamic display resize, clipboard, file transfer, and audio without external native runtime binaries.

## Scope and Trust Boundary

- **Local VMMS Only**: Connections are fixed to `127.0.0.1:2179` (`RDP_PRECONNECTION_PDU_V2`). Before starting TLS or SSPI authentication, HvRDP verifies that the established TCP peer socket belongs to the running `%SystemRoot%\System32\vmms.exe` service process. Arbitrary remote hosts, ports, or custom network streams are not exposed.
- **Host Authorization Without Virtual Machine Credential Delegation**: Outer authentication uses Windows SSPI (`SslStream` and CredSSP) under the calling host user's Hyper-V permissions, while sending empty interactive credentials to the virtual machine. Both Windows virtual machines and Linux `xrdp` virtual machines over Hyper-V `hv_sock` are supported.
- **NativeAOT Ready**: Compatible with `.NET 11` NativeAOT and full trimming on `win-x64` and `win-arm64`, relying only on inbox Windows APIs (`SChannel`, `secur32.dll`, `d3d11.dll`, `dxgi.dll`, and Windows Media Foundation).

## Features

- **Basic Session (`EnhancedMode = false`)**:
  - Local shared-memory frame buffer redirection delivering reference-counted top-down BGRA32 `HvRdpFrame` leases with incremental dirty regions.
  - PC/AT scan-code keyboard input, lock-key synchronization, and absolute pointer input.
- **Enhanced Session (`EnhancedMode = true`)**:
  - Graphics pipeline (`rdpgfx`) across `FrameRate`, `Balanced`, and `Quality` modes.
  - Direct3D 11 surface composition and hardware video decoding (`H.264`, `AVC444`, `HEVC`) via inbox Media Foundation transforms, with managed software decoders for `RLE`, `Planar`, `NSCodec`, `ClearCodec`, `RemoteFX`, and `Progressive`.
  - Shared Direct3D 11 NT texture handle delivery (`SubscribeGpuFrames`) with on-demand fallback to CPU frame readback (`CaptureFrame` / `FrameReceived`).
  - Dynamic resolution and DPI scaling (`Input.RequestResize`), Unicode keyboard input, and relative pointer input.
  - Bidirectional clipboard (`Clipboard`) supporting Unicode text, RTF, HTML, DIB/DIBv5, PNG, and 64-bit streaming file lists with relative-path validation.
  - Bidirectional PCM audio playback (`AudioOutput`) and microphone capture (`AudioInput`) in 16-bit integer and 32-bit float formats.

## Usage

```csharp
using HvRDP;

var options = new HvRdpSessionOptions
{
    VmId = vmId,
    EnhancedMode = true,
    Width = 1920,
    Height = 1080,
    DesktopScale = 125,
    Quality = HvRdpQualityMode.Balanced,
};

await using var session = new HvRdpSession(options);

session.Connected += info =>
{
    Console.WriteLine($"Connected (Enhanced={info.EnhancedMode})");
};

session.FrameReceived += frame =>
{
    // Retain() extends the frame buffer lifetime beyond this callback if needed.
    ReadOnlySpan<byte> bgra = frame.Pixels;
};

using IDisposable gpuSubscription = session.SubscribeGpuFrames(() =>
{
    using HvRdpGpuFrame? gpuFrame = reader.TakeLatest();
    // Present shared NT texture handle on the render thread.
}, out IHvRdpGpuFrameReader reader);

session.Start();
```

## Project Layout

```text
HvRDP.slnx
src/
  HvRDP/          Core library (public session contracts, protocol, channels, codecs, D3D11 graphics)
tests/
  HvRDP.Tests/    Offline unit, golden codec parity, fuzzing, and opt-in live VM integration tests
```

## Build and Test

Requires Windows 10/11 or Windows Server with the `.NET 11` SDK.

```powershell
# Build library and tests
dotnet build HvRDP.slnx -c Release

# Run offline test suite
dotnet test --project tests/HvRDP.Tests/HvRDP.Tests.csproj -c Release --filter "TestCategory!=Integration"

# Pack NuGet package
dotnet pack src/HvRDP/HvRDP.csproj -c Release
```

To run opt-in live Hyper-V session integration tests against a running virtual machine on the local host (requires Hyper-V administrator privileges):

```powershell
$env:HVRDP_LIVE_VM_ID = "<running-vm-guid>"
dotnet test --project tests/HvRDP.Tests/HvRDP.Tests.csproj -c Release --filter "TestCategory=Integration"
```

## License

Released under the [MIT License](LICENSE).

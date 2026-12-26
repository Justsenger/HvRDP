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

This console example takes a virtual machine ID as its first argument. The callback signals that a GPU frame is ready. The consumer uses the reader only after the subscription has been established.

```csharp
using System;
using System.Threading.Tasks;
using HvRDP;

var options = new HvRdpSessionOptions
{
    VmId = Guid.Parse(args[0]),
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

var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
using IDisposable subscription = session.SubscribeGpuFrames(
    () => ready.TrySetResult(), out IHvRdpGpuFrameReader reader);

session.Start();

// Wait up to ten seconds for the first GPU notification. Software rendering uses CPU frames.
if (await Task.WhenAny(ready.Task, Task.Delay(TimeSpan.FromSeconds(10))) == ready.Task)
{
    using HvRdpGpuFrame? frame = reader.TakeLatest();
    if (frame is not null)
        Console.WriteLine($"GPU frame {frame.Sequence} ({frame.Width} × {frame.Height})");
}
```

## Project Layout

```text
HvRDP.slnx
src/
  HvRDP.csproj
  Contracts/      Public API types in the HvRDP namespace
  Session/        Public session, persistent endpoints, input and recovery decisions
  Connection/     One connection, handshake, inbound routing and serialized writes
  Protocol/       Framing, negotiation, activation, licensing, input and updates
  Channels/       Static and dynamic channels, display, audio and clipboard
  Codecs/         CPU bitmap, ClearCodec, NSCodec and RemoteFX decoders
  Graphics/       Classic updates, surface state, D3D11 video and frame publication
  Frames/         Shared CPU compositor, frame leases and geometry
tests/
  HvRDP.Tests.csproj
  Unit/           Offline unit, protocol replay, codec parity and boundary tests
  Integration/    Opt-in live virtual machine tests
  Support/        Shared fixtures and process setup
artifacts/        Generated build, test, publish and package outputs
```

## Build and Test

Requires Windows 10/11 or Windows Server with the `.NET 11` SDK.

```powershell
# Build library and tests
dotnet build HvRDP.slnx -c Release

# Run offline test suite
dotnet test --project tests/HvRDP.Tests.csproj -c Release --filter "TestCategory!=Integration"

# Pack NuGet package
dotnet pack src/HvRDP.csproj -c Release
```

Build, test, and NuGet package outputs are written under `artifacts/`.

To run opt-in live Hyper-V session integration tests against a running virtual machine on the local host (requires Hyper-V administrator privileges):

```powershell
$env:HVRDP_LIVE_VM_ID = "<running-vm-guid>"
dotnet test --project tests/HvRDP.Tests.csproj -c Release --filter "TestCategory=Integration"
```

## License

Released under the [MIT License](LICENSE).

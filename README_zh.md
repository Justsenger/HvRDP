# HvRDP

[English](README.md) | **简体中文**

HvRDP 是面向本地 Windows Hyper-V 控制台连接的 `.NET 11` 托管 RDP 客户端与 Direct3D 11 图形库。它直接连接宿主 `vmms.exe` 在 `127.0.0.1:2179` 提供的控制台监听端口，支持基本会话共享内存帧缓冲与增强会话图形管线、动态分辨率缩放、剪贴板、文件传输及双向音频，不依赖外部原生动态库。

## 适用范围与信任边界

- **仅限本机 VMMS 回环连接**：连接目标固定为 `127.0.0.1:2179`（`RDP_PRECONNECTION_PDU_V2`）。在发起 TLS 或 SSPI 认证前，HvRDP 会核验对端 TCP 套接字归属的进程是否为宿主正在运行的 `%SystemRoot%\System32\vmms.exe` 服务进程，不开放任意远端地址、端口或外部网络流配置。
- **宿主鉴权与零虚拟机凭据委派**：外层连接通过 Windows SSPI（`SslStream` 与 CredSSP）使用当前宿主调用账户的 Hyper-V 权限完成认证，向虚拟机内部发送空白交互凭据。支持 Windows 虚拟机以及通过 Hyper-V `hv_sock` 运行 `xrdp` 的 Linux 虚拟机。
- **支持 NativeAOT 与裁剪**：兼容 `win-x64` 与 `win-arm64` 下的 `.NET 11` NativeAOT 与完整裁剪发布，仅调用 Windows 系统内置组件（`SChannel`、`secur32.dll`、`d3d11.dll`、`dxgi.dll` 与 Windows Media Foundation）。

## 功能概览

- **基本会话（`EnhancedMode = false`）**：
  - 映射宿主本地共享内存帧缓冲，输出带引用计数与增量脏矩形的顶向下 BGRA32 `HvRdpFrame` 帧租约。
  - 支持 PC/AT 扫描码键盘输入、锁定键状态同步与绝对坐标鼠标输入。
- **增强会话（`EnhancedMode = true`）**：
  - 支持 `rdpgfx` 图形管线及 `FrameRate`、`Balanced`、`Quality` 三档画质偏好切换。
  - 基于 Direct3D 11 合成表面并通过系统内置 Media Foundation 硬件解码 `H.264`、`AVC444`、`HEVC`，同时内置 `RLE`、`Planar`、`NSCodec`、`ClearCodec`、`RemoteFX` 与 `Progressive` 托管软件解码回退。
  - 支持通过共享 Direct3D 11 NT 纹理句柄（`SubscribeGpuFrames`）直接交付 GPU 帧，也可按需同步回读为 CPU 帧（`CaptureFrame` / `FrameReceived`）。
  - 支持动态分辨率与 DPI 缩放（`Input.RequestResize`）、Unicode 键盘输入及相对位移鼠标输入。
  - 双向剪贴板（`Clipboard`）支持 Unicode 文本、RTF、HTML、DIB/DIBv5、PNG 以及带相对路径安全校验的 64 位流式文件传输。
  - 双向音频支持 16 位整型与 32 位浮点 PCM 音频播放（`AudioOutput`）和麦克风输入（`AudioInput`）。

## 快速接入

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
    // 如需在回调返回后继续持有像素缓冲区，可调用 frame.Retain()。
    ReadOnlySpan<byte> bgra = frame.Pixels;
};

using IDisposable gpuSubscription = session.SubscribeGpuFrames(() =>
{
    using HvRdpGpuFrame? gpuFrame = reader.TakeLatest();
    // 在渲染线程消费共享 NT 纹理句柄。
}, out IHvRdpGpuFrameReader reader);

session.Start();
```

## 目录结构

```text
HvRDP.slnx
src/
  HvRDP/          核心类库（公开会话契约、协议层、虚拟通道、编解码器、D3D11 图形合成）
tests/
  HvRDP.Tests/    离线单元测试、编解码像素基准测试、模糊测试与可选的实机集成测试
```

## 构建与测试

需要安装 `.NET 11` SDK 的 Windows 10/11 或 Windows Server 环境。

```powershell
# 编译类库与测试工程
dotnet build HvRDP.slnx -c Release

# 运行全部离线测试
dotnet test --project tests/HvRDP.Tests/HvRDP.Tests.csproj -c Release --filter "TestCategory!=Integration"

# 打包 NuGet 包
dotnet pack src/HvRDP/HvRDP.csproj -c Release
```

如需在本机针对正在运行的 Hyper-V 虚拟机执行实机会话集成测试（需管理员权限）：

```powershell
$env:HVRDP_LIVE_VM_ID = "<运行中的虚拟机 GUID>"
dotnet test --project tests/HvRDP.Tests/HvRDP.Tests.csproj -c Release --filter "TestCategory=Integration"
```

## 开源许可

基于 [MIT License](LICENSE) 发布。

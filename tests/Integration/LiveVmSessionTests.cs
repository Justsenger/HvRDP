using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;
using HvRDP.Channels;
using HvRDP.Memory;
using static HvRDP.Graphics.D3D11ComInterop;

namespace HvRDP.Tests;

/// <summary>
/// Opt-in live Hyper-V virtual machine session integration and stress tests.
/// </summary>
[TestClass, TestCategory("Integration"), DoNotParallelize]
public sealed partial class LiveVmSessionTests
{
    private static bool IsTransientGuestRdpIddTeardown(HvRdpDisconnectInfo disc)
        => !disc.CancelledByCaller && disc.NativeSubCode is 0x11u or 0x12u;

    private static bool TryGetLiveVmId(out Guid vmId)
    {
        vmId = Guid.Empty;
        string? raw = Environment.GetEnvironmentVariable("HVRDP_LIVE_VM_ID");
        return !string.IsNullOrWhiteSpace(raw) && Guid.TryParse(raw, out vmId) && vmId != Guid.Empty;
    }

    [TestMethod]
    public async Task Track00_AbiValidationAnd100RoundRapidConnectAbortReconnectZeroLeakStress()
    {
        // 1. Offline ABI & options contract boundaries
        _ = Assert.ThrowsExactly<ArgumentException>(() => new HvRdpSession(new HvRdpSessionOptions { VmId = Guid.Empty }));
        _ = Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new HvRdpSession(new HvRdpSessionOptions { VmId = Guid.NewGuid(), Width = 199 }));
        _ = Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new HvRdpSession(new HvRdpSessionOptions { VmId = Guid.NewGuid(), Height = 8193 }));
        _ = Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new HvRdpSession(new HvRdpSessionOptions { VmId = Guid.NewGuid(), Width = 8192, Height = 8192 }));
        _ = Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new HvRdpSession(new HvRdpSessionOptions { VmId = Guid.NewGuid(), DesktopScale = 99 }));
        _ = Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new HvRdpSession(new HvRdpSessionOptions { VmId = Guid.NewGuid(), DesktopScale = 501 }));
        _ = Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new HvRdpSession(new HvRdpSessionOptions { VmId = Guid.NewGuid(), ConnectTimeout = TimeSpan.Zero }));

        await using (var unstarted = new HvRdpSession(new HvRdpSessionOptions { VmId = Guid.NewGuid() }))
        {
            Assert.IsNull(unstarted.CaptureFrame());
            Assert.IsFalse(unstarted.Input.SendScanCode(0x1E, false, true));
            Assert.IsFalse(unstarted.Input.RequestResize(1280, 720));
        }

        if (!TryGetLiveVmId(out Guid vmId))
            return;

        // 2. Warmup 4 rounds (Basic + Enhanced + rapid abort) so JIT, threadpool, and COM singletons settle
        for (int w = 0; w < 4; w++)
        {
            bool enhanced = (w & 1) != 0;
            await using var warm = new HvRdpSession(new HvRdpSessionOptions
            {
                VmId = vmId,
                EnhancedMode = enhanced,
                Width = 1024,
                Height = 768,
                ConnectTimeout = TimeSpan.FromSeconds(15),
            });

            var warmFrameTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using IDisposable warmGpu = warm.SubscribeGpuFrames(() => warmFrameTcs.TrySetResult(true), out _);
            warm.FrameReceived += _ => warmFrameTcs.TrySetResult(true);
            warm.Start();

            if (w < 2)
                _ = await Task.WhenAny(warmFrameTcs.Task, Task.Delay(3000));
            else
                await Task.Delay(10);
        }

        ForceFullGc();
        using var proc = Process.GetCurrentProcess();
        proc.Refresh();
        long baselineUnmanagedAllocs = FrameLeasePool.ActiveUnmanagedAllocations;
        long baselineUnmanagedBytes = FrameLeasePool.TotalAllocatedUnmanagedBytes;
        int baselineHandles = proc.HandleCount;
        long baselineManagedBytes = GC.GetTotalMemory(forceFullCollection: true);

        // 3. 100-round rapid connect / abort / reconnect zero-leak stress
        var rng = new Random(0x484C_4B30);
        int fullFramesObserved = 0;

        for (int round = 0; round < 100; round++)
        {
            bool fullCycle = (round % 10) == 0;
            // Keep rapid aborts in basic mode to avoid interrupting the virtual machine's
            // indirect display driver during attach. Full cycles exercise both teardown paths.
            bool enhanced = fullCycle && ((round / 10) % 2 == 1);

            for (int attempt = 0; ; attempt++)
            {
                var discTcs = new TaskCompletionSource<HvRdpDisconnectInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
                var readyTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

                var session = new HvRdpSession(new HvRdpSessionOptions
                {
                    VmId = vmId,
                    EnhancedMode = enhanced,
                    Width = 1024,
                    Height = 768,
                    ConnectTimeout = TimeSpan.FromSeconds(15),
                });

                session.Disconnected += d => discTcs.TrySetResult(d);
                session.FrameReceived += f =>
                {
                    if (CountCpuNonBlackPixels(f.Pixels) > 256)
                        readyTcs.TrySetResult(true);
                };
                using IDisposable gpuSub = session.SubscribeGpuFrames(() => readyTcs.TrySetResult(true), out IHvRdpGpuFrameReader gpuReader);

                session.Start();

                if (fullCycle)
                {
                    var waitSw = Stopwatch.StartNew();
                    while (!readyTcs.Task.IsCompleted && !discTcs.Task.IsCompleted && waitSw.Elapsed < TimeSpan.FromSeconds(8))
                    {
                        _ = session.Input.SendPointer((ushort)(200 + (waitSw.ElapsedMilliseconds % 120)), 240);
                        _ = await Task.WhenAny(readyTcs.Task, discTcs.Task, Task.Delay(100));
                    }

                    if (!readyTcs.Task.IsCompleted && discTcs.Task.IsCompleted && enhanced && attempt < 2 &&
                        IsTransientGuestRdpIddTeardown(await discTcs.Task))
                    {
                        await session.DisposeAsync();
                        await Task.Delay(600);
                        continue;
                    }

                    if (readyTcs.Task.IsCompleted)
                    {
                        fullFramesObserved++;
                        using HvRdpGpuFrame? gf = gpuReader.TakeLatest();
                        using HvRdpFrame? cf = session.CaptureFrame();
                    }
                }
                else
                {
                    await Task.Delay(rng.Next(0, 15));
                }

                await session.DisposeAsync();
                _ = await discTcs.Task.WaitAsync(TimeSpan.FromSeconds(10));
                break;
            }
        }

        ForceFullGc();
        await Task.Delay(100);
        ForceFullGc();
        proc.Refresh();

        long finalUnmanagedAllocs = FrameLeasePool.ActiveUnmanagedAllocations;
        long finalUnmanagedBytes = FrameLeasePool.TotalAllocatedUnmanagedBytes;
        int finalHandles = proc.HandleCount;
        long finalManagedBytes = GC.GetTotalMemory(forceFullCollection: true);

        Assert.IsGreaterThanOrEqualTo(10, fullFramesObserved, "Expected full-cycle rounds in 100-round stress to render frames.");
        Assert.IsLessThanOrEqualTo(baselineUnmanagedAllocs, finalUnmanagedAllocs, $"Unmanaged pool allocations leaked: {baselineUnmanagedAllocs} -> {finalUnmanagedAllocs}");
        Assert.IsLessThanOrEqualTo(baselineUnmanagedBytes, finalUnmanagedBytes, $"Unmanaged pool bytes leaked: {baselineUnmanagedBytes} -> {finalUnmanagedBytes}");
        Assert.IsLessThanOrEqualTo(baselineHandles + 32, finalHandles, $"OS handle count grew excessively across 100 rounds: {baselineHandles} -> {finalHandles}");
        Assert.IsLessThanOrEqualTo(baselineManagedBytes + (24L * 1024 * 1024), finalManagedBytes, $"Managed heap grew excessively across 100 rounds: {baselineManagedBytes} -> {finalManagedBytes}");
    }

    private static void ForceFullGc()
    {
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
    }

    private static byte[] BuildLongFormatListPdu(params (uint Id, string? Name)[] formats)
    {
        using var ms = new MemoryStream();
        Span<byte> id4 = stackalloc byte[4];
        foreach (var (id, name) in formats)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(id4, id);
            ms.Write(id4);
            if (!string.IsNullOrEmpty(name))
                ms.Write(Encoding.Unicode.GetBytes(name));
            ms.Write([0, 0]);
        }
        return CliprdrChannel.BuildPacket(CliprdrChannel.CbFormatList, 0, ms.ToArray());
    }

    private static long CountCpuNonBlackPixels(ReadOnlySpan<byte> bgra)
    {
        long count = 0;
        for (int i = 0; i + 3 < bgra.Length; i += 4)
        {
            if ((bgra[i] | bgra[i + 1] | bgra[i + 2]) != 0)
                count++;
        }
        return count;
    }

    private static unsafe long CountGpuNonBlackPixels(HvRdpGpuFrame gf)
    {
        Span<uint> levels = [D3D_FEATURE_LEVEL_11_1, D3D_FEATURE_LEVEL_11_0, D3D_FEATURE_LEVEL_10_0];
        int hr = D3D11CreateDevice(null, D3D_DRIVER_TYPE_HARDWARE, D3D11_CREATE_DEVICE_BGRA_SUPPORT, levels, out void* cdev, out _, out void* cctx);
        if (Failed(hr))
            hr = D3D11CreateDevice(null, D3D_DRIVER_TYPE_WARP, D3D11_CREATE_DEVICE_BGRA_SUPPORT, levels, out cdev, out _, out cctx);
        if (Failed(hr) || cdev == null || cctx == null)
            return 0;

        void* dev1 = null;
        void* sharedTex = null;
        void* mutex = null;
        void* stg = null;
        try
        {
            if (Failed(QueryInterface(cdev, IID_ID3D11Device1, out dev1)) || dev1 == null ||
                Failed(Device1_OpenSharedResource1(dev1, gf.TextureHandle.DangerousGetHandle(), IID_ID3D11Texture2D, out sharedTex)) || sharedTex == null ||
                Failed(QueryInterface(sharedTex, IID_IDXGIKeyedMutex, out mutex)) || mutex == null)
            {
                return 0;
            }

            Texture2D_GetDesc(sharedTex, out D3D11_TEXTURE2D_DESC sd);
            if (KeyedMutex_AcquireSync(mutex, gf.ReadKey, 1000) != S_OK)
                return 0;

            try
            {
                D3D11_TEXTURE2D_DESC stgd = sd;
                stgd.Usage = D3D11_USAGE_STAGING;
                stgd.BindFlags = 0;
                stgd.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
                stgd.MiscFlags = 0;
                if (Failed(Device_CreateTexture2D(cdev, in stgd, out stg)) || stg == null)
                    return 0;

                Context_CopyResource(cctx, stg, sharedTex);
                if (Failed(Context_Map(cctx, stg, 0, D3D11_MAP_READ, 0, out D3D11_MAPPED_SUBRESOURCE map)))
                    return 0;

                try
                {
                    long nonBlack = 0;
                    byte* basePtr = (byte*)map.pData;
                    for (uint y = 0; y < sd.Height; y++)
                    {
                        byte* row = basePtr + y * map.RowPitch;
                        for (uint x = 0; x < sd.Width; x++)
                        {
                            if ((row[x * 4] | row[x * 4 + 1] | row[x * 4 + 2]) != 0)
                                nonBlack++;
                        }
                    }
                    return nonBlack;
                }
                finally
                {
                    Context_Unmap(cctx, stg, 0);
                }
            }
            finally
            {
                _ = KeyedMutex_ReleaseSync(mutex, gf.ReturnKey);
            }
        }
        finally
        {
            SafeRelease(ref stg);
            SafeRelease(ref mutex);
            SafeRelease(ref sharedTex);
            SafeRelease(ref dev1);
            SafeRelease(ref cctx);
            SafeRelease(ref cdev);
        }
    }

    private sealed class CallbackPacketTap(Action<HvRdpPacketDirection, HvRdpPacketLayer, string, ReadOnlySpan<byte>> onPacket) : IHvRdpPacketTap
    {
        public void OnPacket(HvRdpPacketDirection direction, HvRdpPacketLayer layer, string channelOrPduTag, ReadOnlySpan<byte> payload)
            => onPacket(direction, layer, channelOrPduTag, payload);

        public void OnFrameCommitted(long sequence, int width, int height, ReadOnlySpan<byte> bgraPixels)
        {
        }
    }
}

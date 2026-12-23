using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using static HvRDP.Graphics.D3D11.D3D11ComInterop;

namespace HvRDP.Graphics.D3D11;

/// <summary>
/// 4-slot <c>DXGI_FORMAT_B8G8R8A8_UNORM</c> <c>SHARED_NTHANDLE | SHARED_KEYEDMUTEX</c> texture pool
/// for zero-copy cross-D3D11/D3D12/Avalonia presentation, with duplicated NT handle ownership per consumer lease.
/// </summary>
internal sealed unsafe partial class SharedTexturePool : IDisposable
{
    [LibraryImport("kernel32.dll", EntryPoint = "GetCurrentProcess")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial nint GetCurrentProcess();

    [LibraryImport("kernel32.dll", EntryPoint = "DuplicateHandle", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DuplicateKernelHandle(
        nint hSourceProcessHandle,
        nint hSourceHandle,
        nint hTargetProcessHandle,
        out nint lpTargetHandle,
        uint dwDesiredAccess,
        [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle,
        uint dwOptions);

    [LibraryImport("kernel32.dll", EntryPoint = "CloseHandle", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseKernelHandle(nint hObject);

    internal static int LiveSlots;

    private struct PoolSlot
    {
        public void* Texture;
        public void* KeyedMutex;
        public nint SharedHandle;
        public ulong ReadKey;
        public ulong ReturnKey;
        public ulong ExpectedAcquireKey;
        public bool HandedOut;
    }

    private readonly object _poolLock = new();
    private readonly PoolSlot[] _slots = new PoolSlot[HvRdpLimits.GpuTexturePoolSlots];
    private readonly long _adapterLuid;
    private readonly List<Action> _callbacks = new(2);

    private int _poolWidth;
    private int _poolHeight;
    private uint _lastPublishedSlot;
    private int _latestSlot = -1;
    private ulong _epoch = 1;
    private long _gpuSequence;
    private ulong _nextMutexKey;
    private bool _gpuReadyForTake;
    private int _openCount;
    private bool _cpuForced;
    private bool _disposed;

    public SharedTexturePool(long adapterLuid)
    {
        _adapterLuid = adapterLuid;
    }

    public long CurrentSequence
    {
        get
        {
            lock (_poolLock)
                return _gpuSequence;
        }
    }

    public long AdvanceSequenceOnly()
    {
        lock (_poolLock)
            return ++_gpuSequence;
    }

    public void GetDeliveryMode(int outWidth, int outHeight, out bool useGpu, out bool needsResize)
    {
        lock (_poolLock)
        {
            useGpu = !_disposed && _openCount > 0 && !_cpuForced;
            needsResize = _poolWidth != outWidth || _poolHeight != outHeight;
        }
    }

    public bool IsReadyForTake
    {
        get
        {
            lock (_poolLock)
                return _gpuReadyForTake;
        }
    }

    public void OpenSubscriber(Action callback)
    {
        lock (_poolLock)
        {
            _openCount++;
            _cpuForced = false;
            _callbacks.Add(callback);
        }
    }

    public bool CloseSubscriber(Action callback)
    {
        lock (_poolLock)
        {
            _ = _callbacks.Remove(callback);
            if (_openCount > 0)
                _openCount--;

            bool closedAll = _openCount == 0;
            if (closedAll)
            {
                _gpuReadyForTake = false;
                _callbacks.Clear();
            }
            return closedAll;
        }
    }

    public (ulong NewEpoch, long Sequence) RequestCpuFallback()
    {
        lock (_poolLock)
        {
            _cpuForced = true;
            _gpuReadyForTake = false;
            ulong nextEpoch = ++_epoch;
            return (nextEpoch, _gpuSequence);
        }
    }

    internal void DiscardPendingFrame()
    {
        lock (_poolLock)
            _gpuReadyForTake = false;
    }

    public HvRdpGpuFrame? TakeLatest()
    {
        lock (_poolLock)
        {
            if (_disposed || _openCount == 0 || _cpuForced || !_gpuReadyForTake ||
                _latestSlot < 0 || _latestSlot >= HvRdpLimits.GpuTexturePoolSlots)
            {
                return null;
            }

            ref PoolSlot slot = ref _slots[_latestSlot];
            if (slot.SharedHandle == 0)
                return null;

            nint curProc = GetCurrentProcess();
            if (!DuplicateKernelHandle(curProc, slot.SharedHandle, curProc, out nint dup, 0, false, DUPLICATE_SAME_ACCESS) || dup == 0)
                return null;

            slot.HandedOut = true;
            _gpuReadyForTake = false;

            return new HvRdpGpuFrame(
                adapterLuid: _adapterLuid,
                epoch: _epoch,
                sequence: _gpuSequence,
                slot: _latestSlot,
                width: _poolWidth,
                height: _poolHeight,
                textureHandle: new SafeFileHandle(dup, ownsHandle: true),
                readKey: slot.ReadKey,
                returnKey: slot.ReturnKey);
        }
    }

    public bool Resize(void* d3dDevice, int width, int height)
    {
        if (d3dDevice == null || width <= 0 || height <= 0)
            return false;

        PoolSlot[] replacement = new PoolSlot[HvRdpLimits.GpuTexturePoolSlots];
        D3D11_TEXTURE2D_DESC td = new()
        {
            Width = (uint)width,
            Height = (uint)height,
            MipLevels = 1,
            ArraySize = 1,
            Format = DXGI_FORMAT_B8G8R8A8_UNORM,
            SampleDesc = new DXGI_SAMPLE_DESC { Count = 1, Quality = 0 },
            Usage = D3D11_USAGE_DEFAULT,
            BindFlags = D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_RENDER_TARGET,
            CPUAccessFlags = 0,
            MiscFlags = D3D11_RESOURCE_MISC_SHARED_NTHANDLE | D3D11_RESOURCE_MISC_SHARED_KEYEDMUTEX,
        };

        for (int i = 0; i < HvRdpLimits.GpuTexturePoolSlots; i++)
        {
            ref PoolSlot s = ref replacement[i];
            if (Failed(Device_CreateTexture2D(d3dDevice, in td, out s.Texture)) || s.Texture == null)
            {
                ReleaseSlotArray(replacement);
                return false;
            }

            Interlocked.Increment(ref LiveSlots);
            if (Failed(QueryInterface(s.Texture, IID_IDXGIKeyedMutex, out s.KeyedMutex)) || s.KeyedMutex == null)
            {
                ReleaseSlotArray(replacement);
                return false;
            }

            if (Failed(QueryInterface(s.Texture, IID_IDXGIResource1, out void* res1)) || res1 == null)
            {
                ReleaseSlotArray(replacement);
                return false;
            }

            int hr = Resource1_CreateSharedHandle(res1, GENERIC_ALL, out s.SharedHandle);
            SafeRelease(ref res1);
            if (Failed(hr) || s.SharedHandle == 0)
            {
                ReleaseSlotArray(replacement);
                return false;
            }
        }

        PoolSlot[] retired = new PoolSlot[HvRdpLimits.GpuTexturePoolSlots];
        lock (_poolLock)
        {
            Array.Copy(_slots, retired, HvRdpLimits.GpuTexturePoolSlots);
            Array.Copy(replacement, _slots, HvRdpLimits.GpuTexturePoolSlots);
            _poolWidth = width;
            _poolHeight = height;
            _latestSlot = -1;
            _gpuReadyForTake = false;
            _epoch++;
        }

        ReleaseSlotArray(retired);
        return true;
    }

    /// <summary>
    /// Acquires the next available shared slot, copies <paramref name="srcTexBgra"/>, releases the keyed mutex
    /// with a monotonic <c>readKey</c>, and returns subscriber callbacks to fire outside locks.
    /// Must be called under the pipeline's outer lock.
    /// </summary>
    public bool TryPublish(
        void* d3dContext,
        void* srcTexBgra,
        int surfWidth,
        int surfHeight,
        int originX,
        int originY,
        int outWidth,
        int outHeight,
        out Action[]? callbacksToInvoke)
    {
        callbacksToInvoke = null;
        int chosen = AcquireSlot();
        if (chosen < 0)
            return false;

        void* dstTex = _slots[chosen].Texture;
        void* dstMutex = _slots[chosen].KeyedMutex;
        if (dstTex == null || dstMutex == null)
            return false;

        if (originX == 0 && originY == 0 && surfWidth == outWidth && surfHeight == outHeight)
        {
            Context_CopyResource(d3dContext, dstTex, srcTexBgra);
        }
        else
        {
            int dx = Math.Max(0, originX);
            int dy = Math.Max(0, originY);
            int maxW = Math.Min(surfWidth, outWidth - dx);
            int maxH = Math.Min(surfHeight, outHeight - dy);
            if (maxW > 0 && maxH > 0)
            {
                D3D11_BOX srcBox = new()
                {
                    Left = 0,
                    Top = 0,
                    Front = 0,
                    Right = (uint)maxW,
                    Bottom = (uint)maxH,
                    Back = 1,
                };
                Context_CopySubresourceRegion(d3dContext, dstTex, 0, (uint)dx, (uint)dy, 0, srcTexBgra, 0, &srcBox);
            }
        }

        ulong rk = ++_nextMutexKey;
        ulong retk = ++_nextMutexKey;
        if (KeyedMutex_ReleaseSync(dstMutex, rk) != S_OK)
            return false;

        lock (_poolLock)
        {
            ref PoolSlot dst = ref _slots[chosen];
            dst.ReadKey = rk;
            dst.ReturnKey = retk;
            dst.ExpectedAcquireKey = rk;
            dst.HandedOut = false;

            _lastPublishedSlot = (uint)chosen;
            _latestSlot = chosen;
            _gpuSequence++;
            _gpuReadyForTake = true;
            if (_callbacks.Count > 0)
                callbacksToInvoke = _callbacks.ToArray();
        }

        return true;
    }

    private int AcquireSlot()
    {
        int waitSlot = -1;
        ulong returnKey = 0;
        void* waitMutex = null;

        lock (_poolLock)
        {
            for (uint step = 0; step < HvRdpLimits.GpuTexturePoolSlots; step++)
            {
                uint idx = (_lastPublishedSlot + 1u + step) % HvRdpLimits.GpuTexturePoolSlots;
                ref PoolSlot slot = ref _slots[idx];
                if (slot.KeyedMutex == null)
                    continue;

                ulong key = slot.HandedOut ? slot.ReturnKey : slot.ExpectedAcquireKey;
                if (KeyedMutex_AcquireSync(slot.KeyedMutex, key, 0) == S_OK)
                {
                    if ((int)idx == _latestSlot)
                        _gpuReadyForTake = false;
                    return (int)idx;
                }

                if (slot.HandedOut && waitSlot < 0)
                {
                    waitSlot = (int)idx;
                    returnKey = slot.ReturnKey;
                    waitMutex = slot.KeyedMutex;
                }
            }
        }

        if (waitSlot >= 0 && waitMutex != null && KeyedMutex_AcquireSync(waitMutex, returnKey, 2) == S_OK)
            return waitSlot;

        return -1;
    }

    private static void ReleaseSlotArray(PoolSlot[] slots)
    {
        for (int i = 0; i < slots.Length; i++)
        {
            if (slots[i].SharedHandle != 0)
            {
                _ = CloseKernelHandle(slots[i].SharedHandle);
                slots[i].SharedHandle = 0;
            }
            SafeRelease(ref slots[i].KeyedMutex);
            if (slots[i].Texture != null) Interlocked.Decrement(ref LiveSlots);
            SafeRelease(ref slots[i].Texture);
        }
    }

    public void Dispose()
    {
        PoolSlot[] retired = new PoolSlot[HvRdpLimits.GpuTexturePoolSlots];
        lock (_poolLock)
        {
            if (_disposed)
                return;
            _disposed = true;
            _gpuReadyForTake = false;
            _callbacks.Clear();
            Array.Copy(_slots, retired, HvRdpLimits.GpuTexturePoolSlots);
            Array.Clear(_slots);
        }
        ReleaseSlotArray(retired);
    }
}

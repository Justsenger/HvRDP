using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using static HvRDP.Graphics.D3D11ComInterop;

namespace HvRDP.Graphics;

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
        out SafeFileHandle lpTargetHandle,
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
    private long _adapterLuid;
    private bool _replace;
    private ulong? _blockedSince;
    private readonly List<Action> _callbacks = new(2);

    private int _poolWidth;
    private int _poolHeight;
    private uint _lastPublishedSlot;
    private int _latestSlot = -1;
    private ulong _epoch = 1;
    private int _deviceGeneration;
    private long _gpuSequence;
    private ulong _nextMutexKey;
    private bool _gpuReadyForTake;
    private bool _pendingHasNewContent;
    private int _openCount;
    private bool _cpuForced;
    private volatile bool _disposed;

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

    internal ulong CurrentEpoch
    {
        get { lock (_poolLock) return _epoch; }
    }

    public long AdvanceSequenceOnly(bool resized = false)
    {
        lock (_poolLock)
        {
            if (resized) _epoch++;
            return ++_gpuSequence;
        }
    }

    // Under the outer pipeline lock. A Direct subscriber needs no shared slots.
    internal void OpenDirect()
    {
        lock (_poolLock) _cpuForced = false;
        RetireUnusedSlots();
    }

    internal void RetireUnusedSlots()
    {
        lock (_poolLock)
        {
            if (_openCount != 0 || _poolWidth == 0 || _disposed) return;
        }
        ResetDevice(_adapterLuid);
    }

    public bool GetDeliveryMode(int outWidth, int outHeight, out bool useGpu, out bool needsResize)
    {
        lock (_poolLock)
        {
            useGpu = !_disposed && _openCount > 0 && !_cpuForced;
            needsResize = _replace || _poolWidth != outWidth || _poolHeight != outHeight;
            return !_disposed && !_cpuForced;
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
                _pendingHasNewContent = false;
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
            _pendingHasNewContent = false;
            ulong nextEpoch = ++_epoch;
            return (nextEpoch, _gpuSequence);
        }
    }

    internal void DiscardPendingFrame()
    {
        lock (_poolLock)
        {
            _gpuReadyForTake = false;
            _pendingHasNewContent = false;
        }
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
            bool duplicated = DuplicateKernelHandle(curProc, slot.SharedHandle, curProc,
                out SafeFileHandle handle, 0, false, DUPLICATE_SAME_ACCESS);
            bool transferred = false;
            try
            {
                if (!duplicated || handle.IsInvalid)
                    return null;

                bool isRefinement = !_pendingHasNewContent;
                var frame = new HvRdpGpuFrame(_adapterLuid, _epoch, _gpuSequence, _latestSlot,
                    _poolWidth, _poolHeight, handle, slot.ReadKey, slot.ReturnKey, isRefinement);
                slot.HandedOut = true;
                _gpuReadyForTake = false;
                _pendingHasNewContent = false;
                transferred = true;
                return frame;
            }
            finally
            {
                if (!transferred) handle.Dispose();
            }
        }
    }

    public bool Resize(void* d3dDevice, int width, int height)
    {
        if (d3dDevice == null || width <= 0 || height <= 0 || _disposed)
            return false;

        int generation = Volatile.Read(ref _deviceGeneration);
        PoolSlot[] replacement = new PoolSlot[_slots.Length];
        PoolSlot[] retired = new PoolSlot[_slots.Length];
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

        bool committed = false;
        try
        {
            for (int i = 0; i < replacement.Length; i++)
            {
                ref PoolSlot s = ref replacement[i];
                int hr = Device_CreateTexture2D(d3dDevice, in td, out s.Texture);
                if (s.Texture != null) Interlocked.Increment(ref LiveSlots);
                if (Failed(hr) || s.Texture == null ||
                    Failed(QueryInterface(s.Texture, IID_IDXGIKeyedMutex, out s.KeyedMutex)) || s.KeyedMutex == null)
                    return false;

                void* res1 = null;
                try
                {
                    if (Failed(QueryInterface(s.Texture, IID_IDXGIResource1, out res1)) || res1 == null ||
                        Failed(Resource1_CreateSharedHandle(res1, GENERIC_ALL, out s.SharedHandle)) || s.SharedHandle == 0)
                        return false;
                }
                finally
                {
                    SafeRelease(ref res1);
                }
            }

            lock (_poolLock)
            {
                if (_disposed || generation != _deviceGeneration)
                    return false;

                Array.Copy(_slots, retired, _slots.Length);
                Array.Copy(replacement, _slots, _slots.Length);
                committed = true;
                _replace = false;
                _blockedSince = null;
                _poolWidth = width;
                _poolHeight = height;
                _latestSlot = -1;
                _gpuReadyForTake = false;
                _pendingHasNewContent = false;
                _epoch++;
            }
            return true;
        }
        finally
        {
            ReleaseSlotArray(committed ? retired : replacement);
        }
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
        ulong nowMs,
        out Action[]? callbacksToInvoke,
        bool isRefinement = false)
    {
        callbacksToInvoke = null;
        // Mapping and scaling are performed on the canvas; rotating slots always copy full frame.
        if (d3dContext == null || srcTexBgra == null || originX != 0 || originY != 0 ||
            surfWidth != outWidth || surfHeight != outHeight || outWidth != _poolWidth || outHeight != _poolHeight)
            return false;
        Texture2D_GetDesc(srcTexBgra, out var desc);
        if (desc.Width != outWidth || desc.Height != outHeight || desc.Format != DXGI_FORMAT_B8G8R8A8_UNORM ||
            desc.MipLevels != 1 || desc.ArraySize != 1 || desc.SampleDesc.Count != 1 || desc.SampleDesc.Quality != 0)
            return false;

        int chosen = AcquireSlot(nowMs, srcTexBgra);
        if (chosen < 0)
            return false;

        void* dstTex = _slots[chosen].Texture;
        void* dstMutex = _slots[chosen].KeyedMutex;
        ulong rk = ++_nextMutexKey;
        ulong retk = ++_nextMutexKey;
        bool copied = false;
        bool released;
        try
        {
            Context_CopyResource(d3dContext, dstTex, srcTexBgra);
            copied = true;
        }
        finally
        {
            released = KeyedMutex_ReleaseSync(dstMutex, rk) == S_OK;
            if (!copied || !released)
            {
                lock (_poolLock) InvalidateLocked();
            }
        }
        if (!released) return false;

        lock (_poolLock)
        {
            _blockedSince = null;
            ref PoolSlot dst = ref _slots[chosen];
            dst.ReadKey = rk;
            dst.ReturnKey = retk;
            dst.ExpectedAcquireKey = rk;
            dst.HandedOut = false;

            _lastPublishedSlot = (uint)chosen;
            _latestSlot = chosen;
            _gpuSequence++;
            _gpuReadyForTake = true;
            if (!isRefinement)
                _pendingHasNewContent = true;
            if (_callbacks.Count > 0)
                callbacksToInvoke = _callbacks.ToArray();
        }

        return true;
    }

    internal static bool Abandoned(int status) => status == 0x80;

    private void InvalidateLocked()
    {
        _replace = true;
        _latestSlot = -1;
        _gpuReadyForTake = false;
        _pendingHasNewContent = false;
    }

    internal void ResetDevice(long adapter)
    {
        PoolSlot[] retired = new PoolSlot[_slots.Length];
        lock (_poolLock)
        {
            InvalidateLocked();
            Array.Copy(_slots, retired, _slots.Length);
            Array.Clear(_slots);
            _blockedSince = null;
            _poolWidth = _poolHeight = 0;
            _adapterLuid = adapter;
            _deviceGeneration++;
            _epoch++;
        }
        ReleaseSlotArray(retired);
    }

    private int AcquireSlot(ulong now, void* source)
    {
        lock (_poolLock)
        {
            if (_replace || _disposed) return -1;
            // 不能绕过读键把池内纹理当作发布源，即使本次写入另一个槽。
            foreach (ref readonly var candidate in _slots.AsSpan())
                if (candidate.Texture == source) return -1;

            for (uint step = 0; step < _slots.Length; step++)
            {
                int idx = (int)((_lastPublishedSlot + 1u + step) % _slots.Length);
                ref PoolSlot slot = ref _slots[idx];
                if (slot.KeyedMutex == null || slot.Texture == null) continue;
                ulong key = slot.HandedOut ? slot.ReturnKey : slot.ExpectedAcquireKey;
                int hr = KeyedMutex_AcquireSync(slot.KeyedMutex, key, 0);
                if (hr == S_OK)
                {
                    if (idx == _latestSlot) _gpuReadyForTake = false;
                    return idx;
                }
                if (Abandoned(hr) || Failed(hr))
                {
                    // 只有 S_OK 才确认取得所有权。遗弃的互斥量随整代退役。
                    InvalidateLocked();
                    return -1;
                }
            }

            // A renderer can discard a handle without ever opening its read key.
            // Retire that generation instead of reclaiming a live consumer's texture.
            if (_blockedSince is null || now < _blockedSince.Value) _blockedSince = now;
            if (now - _blockedSince.Value >= 100) InvalidateLocked();
            return -1;
        }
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
            _pendingHasNewContent = false;
            _callbacks.Clear();
            Array.Copy(_slots, retired, HvRdpLimits.GpuTexturePoolSlots);
            Array.Clear(_slots);
        }
        ReleaseSlotArray(retired);
    }
}

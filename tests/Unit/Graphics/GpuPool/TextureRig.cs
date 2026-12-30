using HvRDP.Graphics;
using static HvRDP.Graphics.D3D11ComInterop;
using static HvRDP.Tests.GpuMemory.Inspect;

namespace HvRDP.Tests.GpuMemory;

// All immediate-context operations have the same outer lock as FramePublisher.
internal sealed unsafe class TextureRig : IDisposable
{
    internal readonly object Gate = new();
    internal readonly D3D11Backend Backend;
    internal readonly SharedTexturePool Pool;
    internal readonly Action Subscriber = () => { };
    private readonly GfxSurface _source = new() { Width = 32, Height = 24 };
    private void* _consumer;
    private void* _device1;
    private void* _context;
    private readonly List<HandleWitness> _handles = [];
    private readonly int _initial = SharedTexturePool.LiveSlots;
    private bool _disposed;

    internal TextureRig()
    {
        Backend = new(Gate, false, true, true);
        Pool = new(Backend.AdapterLuid);
        try
        {
            Assert.IsTrue(Backend.IsHardwareD3D11);
            Assert.IsTrue(Backend.CreateTexture(_source));
            Backend.Fill(_source, 0xFF112233, [new(0, 0, 32, 24)]);
            Assert.AreEqual(S_OK, QueryInterface(Backend.Device, IID_IDXGIDevice, out void* dxgi));
            void* adapter = null;
            try
            {
                Assert.AreEqual(S_OK, DxgiDevice_GetAdapter(dxgi, out adapter));
                Assert.AreEqual(S_OK, D3D11CreateDevice(adapter, D3D_DRIVER_TYPE_UNKNOWN,
                    D3D11_CREATE_DEVICE_BGRA_SUPPORT, [D3D_FEATURE_LEVEL_11_0], out _consumer, out _, out _context));
                Assert.AreEqual(S_OK, QueryInterface(_consumer, IID_ID3D11Device1, out _device1));
            }
            finally
            {
                SafeRelease(ref adapter);
                SafeRelease(ref dxgi);
            }
            Pool.OpenSubscriber(Subscriber);
            Resize();
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    internal Array Slots => Read<Array>(Pool, "_slots");

    internal void Resize()
    {
        lock (Gate)
        {
            Assert.IsTrue(Pool.Resize(Backend.Device, 32, 24));
            Assert.AreEqual(_initial + 4, SharedTexturePool.LiveSlots);
            foreach (object slot in Slots)
                _handles.Add(new HandleWitness(Read<nint>(slot, "SharedHandle")));
        }
    }

    internal void AssertRetired(bool accepted)
    {
        Pool.Dispose();
        int open = 0;
        foreach (object slot in Slots)
        {
            nint handle = Read<nint>(slot, "SharedHandle");
            if (handle == 0) continue;
            // Duplicating and comparing each object proves the handle is live.
            _handles.Add(new HandleWitness(handle));
            open++;
        }
        Assert.AreEqual((false, 0, 0), (accepted, SharedTexturePool.LiveSlots - _initial, open),
            "Resize accepted, excess LiveSlots, open NT handles after Dispose");
    }

    internal bool Publish(ulong now, out Action[]? notify)
    {
        lock (Gate)
            return Pool.TryPublish(Backend.Context, _source.TexBgra, 32, 24, 0, 0, 32, 24, now, out notify);
    }

    internal bool Publish(ulong now) => Publish(now, out _);

    internal HvRdpGpuFrame Next(ulong now)
    {
        Assert.IsTrue(Publish(now));
        var frame = Pool.TakeLatest();
        Assert.IsNotNull(frame);
        return frame;
    }

    internal bool NeedsResize()
    {
        Pool.GetDeliveryMode(32, 24, out _, out bool resize);
        return resize;
    }

    internal ReadLock Open(HvRdpGpuFrame frame) => new(_device1, frame);

    internal void VerifyPixels(ReadLock reader, uint[]? expected = null)
    {
        var desc = new D3D11_TEXTURE2D_DESC
        {
            Width = 32, Height = 24, MipLevels = 1, ArraySize = 1,
            SampleDesc = new DXGI_SAMPLE_DESC { Count = 1 },
            Format = DXGI_FORMAT_B8G8R8A8_UNORM,
            Usage = D3D11_USAGE_STAGING, CPUAccessFlags = D3D11_CPU_ACCESS_READ
        };
        Assert.AreEqual(S_OK, Device_CreateTexture2D(_consumer, in desc, out void* staging));
        try
        {
            reader.CopyInto(_context, staging);
            Assert.AreEqual(S_OK, Context_Map(_context, staging, 0, D3D11_MAP_READ, 0, out var map));
            try
            {
                Assert.IsGreaterThanOrEqualTo(128u, map.RowPitch);
                for (int y = 0; y < 24; y++)
                {
                    var row = new ReadOnlySpan<uint>((byte*)map.pData + y * map.RowPitch, 32);
                    if (expected is null)
                        Assert.IsFalse(row.ContainsAnyExcept(0xFF112233u), $"Wrong BGRA at row {y}");
                    else
                        Assert.IsTrue(row.SequenceEqual(expected.AsSpan(y * 32, 32)), $"Wrong BGRA at row {y}");
                }
            }
            finally
            {
                Context_Unmap(_context, staging, 0);
            }
        }
        finally
        {
            SafeRelease(ref staging);
        }
    }

    internal sealed class ReadLock : IDisposable
    {
        private void* _texture;
        private void* _mutex;
        private readonly ulong _returnKey;
        private bool _owned;

        internal ReadLock(void* device, HvRdpGpuFrame frame)
        {
            _returnKey = frame.ReturnKey;
            try
            {
                Assert.AreEqual(S_OK, Device1_OpenSharedResource1(device, frame.TextureHandle.DangerousGetHandle(),
                    IID_ID3D11Texture2D, out _texture));
                Texture2D_GetDesc(_texture, out var desc);
                Assert.AreEqual((uint)frame.Width, desc.Width);
                Assert.AreEqual((uint)frame.Height, desc.Height);
                Assert.AreEqual(DXGI_FORMAT_B8G8R8A8_UNORM, desc.Format);
                Assert.AreEqual(S_OK, QueryInterface(_texture, IID_IDXGIKeyedMutex, out _mutex));
                Assert.AreEqual(0x102, KeyedMutex_AcquireSync(_mutex, frame.ReturnKey, 0));
                Assert.AreEqual(S_OK, KeyedMutex_AcquireSync(_mutex, frame.ReadKey, 1000));
                _owned = true;
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        internal void CopyInto(void* context, void* staging)
        {
            Assert.IsTrue(_owned);
            Context_CopyResource(context, staging, _texture);
        }

        public void Dispose()
        {
            int hr = _owned ? KeyedMutex_ReleaseSync(_mutex, _returnKey) : S_OK;
            _owned = false;
            SafeRelease(ref _mutex);
            SafeRelease(ref _texture);
            Assert.AreEqual(S_OK, hr);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Pool.Dispose();
        _source.Dispose();
        SafeRelease(ref _device1);
        SafeRelease(ref _context);
        uint consumerRefs = SafeRelease(ref _consumer);
        Backend.ReleaseD3D11Objects();
        try
        {
            foreach (var handle in _handles) handle.AssertClosed();
            Assert.AreEqual(0u, consumerRefs, "Consumer device reference count");
            Assert.AreEqual(0u, Backend.DeviceRefsAfterRelease, "Producer device reference count");
            Assert.AreEqual(_initial, SharedTexturePool.LiveSlots);
        }
        finally
        {
            foreach (var handle in _handles) handle.Dispose();
        }
    }
}

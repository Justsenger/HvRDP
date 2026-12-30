using System.Runtime.InteropServices;

namespace HvRDP;

/// <summary>Owns references to the session's multithread-protected D3D11 device and immediate context.</summary>
/// <remarks>
/// Keep the lease alive throughout use of its borrowed pointers. Do not release them yourself, change
/// context state, or race their use with disposal. Release dependent resources before disposing the lease.
/// After a device generation change, acquire a new lease before creating the replacement swap chain.
/// </remarks>
public sealed class HvRdpDirectGpuDeviceLease : IDisposable
{
    private nint _device;
    private nint _context;

    internal HvRdpDirectGpuDeviceLease(long luid, long generation, nint device, nint context)
    {
        AdapterLuid = luid;
        DeviceGeneration = generation;
        Marshal.AddRef(device);
        _device = device;
        Marshal.AddRef(context);
        _context = context;
    }

    /// <summary>Local identifier of the selected graphics adapter.</summary>
    public long AdapterLuid { get; }

    /// <summary>Generation to pass to <see cref="IHvRdpDirectGpuFrameReader.TryCopyLatestTo"/>.</summary>
    public long DeviceGeneration { get; }

    /// <summary>Borrowed ID3D11Device pointer, or zero after disposal.</summary>
    public nint D3D11Device => Volatile.Read(ref _device);

    /// <summary>Borrowed ID3D11DeviceContext pointer, or zero after disposal.</summary>
    public nint D3D11Context => Volatile.Read(ref _context);

    /// <summary>Releases the immediate context and device exactly once.</summary>
    public void Dispose()
    {
        Release();
        GC.SuppressFinalize(this);
    }

    private void Release()
    {
        nint device = Interlocked.Exchange(ref _device, 0);
        if (device == 0) return;
        nint context = Interlocked.Exchange(ref _context, 0);
        if (context != 0) Marshal.Release(context);
        Marshal.Release(device);
    }

    /// <summary>Releases outstanding references if the lease was abandoned.</summary>
    ~HvRdpDirectGpuDeviceLease() => Release();
}

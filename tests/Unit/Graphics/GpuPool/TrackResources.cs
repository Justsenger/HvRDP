using System.Reflection;
using System.Runtime.InteropServices;
using HvRDP.Graphics;
using HvRDP.Memory;
using Microsoft.Win32.SafeHandles;
using static HvRDP.Graphics.D3D11ComInterop;

namespace HvRDP.Tests.GpuMemory;

// Compare only objects owned by the test. Process-wide handle counts include
// unrelated activity from the runtime, test runner and display driver.
internal sealed partial class HandleWitness : IDisposable
{
    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial int DuplicateHandle(nint process, nint handle, nint target,
        out SafeFileHandle copy, uint access, int inherit, uint options);

    [LibraryImport("kernelbase.dll")]
    private static partial int CompareObjectHandles(nint first, SafeFileHandle second);

    private readonly nint _value;
    private readonly SafeFileHandle _copy;

    internal HandleWitness(nint value)
    {
        _value = value;
        Assert.AreNotEqual(0, DuplicateHandle(-1, value, -1, out _copy, 0, 0, DUPLICATE_SAME_ACCESS));
        Assert.AreNotEqual(0, CompareObjectHandles(value, _copy));
    }

    internal void AssertClosed() =>
        Assert.AreEqual(0, CompareObjectHandles(_value, _copy), $"Original handle 0x{_value:X} still open.");

    public void Dispose() => _copy.Dispose();
}

internal static class Inspect
{
    private static FieldInfo Field(object instance, string name) =>
        instance.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)
        ?? throw new MissingFieldException(instance.GetType().Name, name);

    internal static T Read<T>(object instance, string name) => (T)Field(instance, name).GetValue(instance)!;

    internal static unsafe nint PointerValue(object instance, string name) =>
        (nint)Pointer.Unbox(Read<object>(instance, name));

    internal static unsafe void SetPointer(object instance, string name, void* value)
    {
        var field = Field(instance, name);
        field.SetValue(instance, Pointer.Box(value, field.FieldType));
    }

    internal static void Set<T>(object instance, string name, T value) =>
        Field(instance, name).SetValue(instance, value);

    internal static HvRdpSession Session(bool software = false) => new(new()
    {
        EnhancedMode = true, VmId = Guid.NewGuid(), Width = 640, Height = 480,
        ForceSoftwareRendering = software
    });

    internal static void Map(GfxSurfacePipeline pipeline, int w = 32, int h = 24, ulong now = 1)
    {
        Assert.IsTrue(pipeline.ResetGraphics(w, h, now));
        Assert.IsTrue(pipeline.CreateSurface(1, w, h, GfxSurfacePixelFormat.Xrgb8888));
        pipeline.MapSurfaceToOutput(1, 0, 0, now);
    }

    internal static void Paint(GfxSurfacePipeline pipeline, byte blue, ulong now = 10, HvRdpRect? bounds = null)
    {
        pipeline.StartFrame(0, blue);
        pipeline.SolidFill(1, blue, 23, 45, [bounds ?? new(0, 0, 32, 24)]);
        pipeline.EndFrame(blue, now);
    }

    internal static void Pixel(HvRdpFrame frame, int x, int y, int blue, int green = 23, int red = 45)
    {
        var offset = y * frame.Stride + x * 4;
        Assert.AreEqual((byte)blue, frame.Pixels[offset], $"B at ({x},{y})");
        Assert.AreEqual((byte)green, frame.Pixels[offset + 1]);
        Assert.AreEqual((byte)red, frame.Pixels[offset + 2]);
        Assert.AreEqual((byte)255, frame.Pixels[offset + 3]);
    }
}

public abstract class TrackResources
{
    private static (long Leases, long Allocations, long Bytes, int Textures) Current =>
        (Interlocked.Read(ref FrameLeasePool.ActiveLeases), FrameLeasePool.ActiveUnmanagedAllocations,
            FrameLeasePool.TotalAllocatedUnmanagedBytes, Volatile.Read(ref SharedTexturePool.LiveSlots));

    private (long, long, long, int) _before;

    [TestInitialize]
    public void RecordResources() => _before = Current;

    [TestCleanup]
    public void CheckResources() =>
        Assert.AreEqual(_before, Current, "Outstanding leases, native allocations, bytes or shared textures.");
}

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using HvRDP;

namespace HvRDP.HardwareVideo.AotSmoke;

internal static class Program
{
    private const int Rounds = 60;

    private static int Main(string[] args)
    {
        if (args is not ["--offline"])
        {
            Console.Error.WriteLine("Usage: HvRDP.HardwareVideo.AotSmoke --offline");
            return 2;
        }

        try
        {
            Require(EnsureLoaded(null), "D3D11 load failed");
            Console.WriteLine($"D3D11 loaded, NativeAOT={!RuntimeFeature.IsDynamicCodeSupported}");
            CheckReleased();
            RunFrame(0, software: true);
            Console.WriteLine("Software fallback: pixel readback OK");
            for (int i = 1; i <= Rounds; i++)
                RunFrame(i, software: false);

            Console.WriteLine($"PASS: {Rounds} hardware cycles, LiveSlots=0, DeviceRefsAfterRelease=0, leases=0, unmanagedBytes=0");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            return 1;
        }
    }

    private static void RunFrame(int index, bool software)
    {
        const int width = 320, height = 201;
        object compositor = NewCompositor(true, null);
        using ((IDisposable)compositor)
        {
            object pipeline = NewPipeline(compositor, software);
            using ((IDisposable)pipeline)
            {
                Require(IsHardware(pipeline) == !software, "Unexpected rendering backend");
                bool avc = CanDecodeH264(pipeline), hevc = CanDecodeHevc(pipeline);
                if (index == 1) Console.WriteLine($"Hardware decoder probes: H.264={avc}, HEVC={hevc}");
                Require(software ? !avc && !hevc : avc && hevc, "Decoder capability mismatch");
                using var subscription = SubscribeGpuFrames(pipeline, static () => { }, out var reader);
                Require(ResetGraphics(pipeline, width, height, 1), "ResetGraphics failed");
                Require(CreateSurface(pipeline, width, height), "CreateSurface failed");
                MapSurfaceToOutput(pipeline, 1, 0, 0, 2);
                byte blue = (byte)(index + 32);
                StartFrame(pipeline, 1, 1);
                SolidFill(pipeline, 1, blue, 96, 180, [new(0, 0, width, height)]);
                EndFrame(pipeline, 1, 3);
                using (var gpu = reader.TakeLatest())
                {
                    if (software)
                        Require(gpu is null, "Software pipeline published a GPU frame");
                    else
                    {
                        Require(gpu is not null && !gpu.TextureHandle.IsInvalid && LiveSlots(null) > 0, "Missing GPU publication");
                        Require(SyncGpuToCpuIfNeeded(pipeline, 4), "Readback failed");
                    }
                }
                using (var frame = CaptureLatestFrame(compositor))
                {
                    Require(frame is { Width: width, Height: height }, "Wrong frame dimensions");
                    var pixels = MemoryMarshal.Cast<byte, uint>(frame!.Pixels);
                    Require(pixels.Length == width * height && !pixels.ContainsAnyExcept(0xFFB46000u | blue),
                        $"Incorrect BGRA in cycle {index}");
                }
                ResetConnection(pipeline, false);
            }
            Require(DeviceRefs(pipeline) == 0, $"Device retained in cycle {index}");
        }
        CheckReleased();
    }

    private static void Require(bool success, string message)
    {
        if (!success) throw new InvalidOperationException(message);
    }

    private static void CheckReleased()
    {
        Require(LiveSlots(null) == 0 && ActiveLeases(null) == 0 && Allocations(null) == 0 && Bytes(null) == 0,
            $"Resources outstanding: slots={LiveSlots(null)}, leases={ActiveLeases(null)}, allocations={Allocations(null)}, bytes={Bytes(null)}");
    }

    // Keep the production assembly and its friend list unchanged. NativeAOT binds
    // these signatures directly, including the internal reference types.
    private const string Pipeline = "HvRDP.Graphics.GfxSurfacePipeline, HvRDP";
    private const string Compositor = "HvRDP.Memory.FrameCompositor, HvRDP";
    private const string Leases = "HvRDP.Memory.FrameLeasePool, HvRDP";

    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod)]
    private static extern bool EnsureLoaded([UnsafeAccessorType("HvRDP.Graphics.D3D11ComInterop, HvRDP")] object? owner);

    [UnsafeAccessor(UnsafeAccessorKind.Constructor)]
    [return: UnsafeAccessorType(Compositor)]
    private static extern object NewCompositor(bool native, Action? available);

    // Bind the one public constructor by a constant type name so the trimmer
    // keeps it. Appending optional arguments must not invalidate the smoke tool.
    private static object NewPipeline(object compositor, bool software)
    {
        var constructor = Type.GetType(Pipeline, true)!.GetConstructors().Single();
        var args = constructor.GetParameters().Select(p => p.DefaultValue).ToArray();
        args[0] = compositor;
        args[1] = (Action)(static () => { });
        args[2] = (Action<uint>)(static _ => { });
        args[5] = software; // forceSoftwareRendering
        return constructor.Invoke(args);
    }

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_IsHardwareD3D11")]
    private static extern bool IsHardware([UnsafeAccessorType(Pipeline)] object pipeline);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_CanDecodeH264")]
    private static extern bool CanDecodeH264([UnsafeAccessorType(Pipeline)] object pipeline);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_CanDecodeHevc")]
    private static extern bool CanDecodeHevc([UnsafeAccessorType(Pipeline)] object pipeline);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_DeviceRefsAfterRelease")]
    private static extern uint DeviceRefs([UnsafeAccessorType(Pipeline)] object pipeline);

    [UnsafeAccessor(UnsafeAccessorKind.Method)]
    private static extern IDisposable SubscribeGpuFrames([UnsafeAccessorType(Pipeline)] object pipeline,
        Action callback, out IHvRdpGpuFrameReader reader);

    [UnsafeAccessor(UnsafeAccessorKind.Method)]
    private static extern bool ResetGraphics([UnsafeAccessorType(Pipeline)] object pipeline, int w, int h, ulong now);

    // UnsafeAccessorType cannot substitute a byte for an internal value type.
    // Constant type and member names keep the enum and the method visible to the trimmer.
    private static bool CreateSurface(object pipeline, int width, int height)
    {
        var format = Enum.Parse(Type.GetType("HvRDP.Graphics.GfxSurfacePixelFormat, HvRDP", true)!, "Xrgb8888");
        var create = Type.GetType(Pipeline, true)!.GetMethod("CreateSurface")!;
        return create.Invoke(pipeline, [(ushort)1, width, height, format]) is true;
    }

    [UnsafeAccessor(UnsafeAccessorKind.Method)]
    private static extern void MapSurfaceToOutput([UnsafeAccessorType(Pipeline)] object pipeline, ushort id, int x, int y, ulong now);

    [UnsafeAccessor(UnsafeAccessorKind.Method)]
    private static extern void StartFrame([UnsafeAccessorType(Pipeline)] object pipeline, uint timestamp, uint id);

    [UnsafeAccessor(UnsafeAccessorKind.Method)]
    private static extern void SolidFill([UnsafeAccessorType(Pipeline)] object pipeline, ushort id, byte b, byte g, byte r,
        ReadOnlySpan<HvRdpRect> rects);

    [UnsafeAccessor(UnsafeAccessorKind.Method)]
    private static extern uint EndFrame([UnsafeAccessorType(Pipeline)] object pipeline, uint id, ulong now);

    [UnsafeAccessor(UnsafeAccessorKind.Method)]
    private static extern bool SyncGpuToCpuIfNeeded([UnsafeAccessorType(Pipeline)] object pipeline, ulong now);

    [UnsafeAccessor(UnsafeAccessorKind.Method)]
    private static extern HvRdpFrame? CaptureLatestFrame([UnsafeAccessorType(Compositor)] object compositor);

    [UnsafeAccessor(UnsafeAccessorKind.Method)]
    private static extern void ResetConnection([UnsafeAccessorType(Pipeline)] object pipeline, bool keepLastFrame);

    [UnsafeAccessor(UnsafeAccessorKind.StaticField)]
    private static extern ref int LiveSlots([UnsafeAccessorType("HvRDP.Graphics.SharedTexturePool, HvRDP")] object? owner);

    [UnsafeAccessor(UnsafeAccessorKind.StaticField)]
    private static extern ref long ActiveLeases([UnsafeAccessorType(Leases)] object? owner);

    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "get_ActiveUnmanagedAllocations")]
    private static extern long Allocations([UnsafeAccessorType(Leases)] object? owner);

    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "get_TotalAllocatedUnmanagedBytes")]
    private static extern long Bytes([UnsafeAccessorType(Leases)] object? owner);
}

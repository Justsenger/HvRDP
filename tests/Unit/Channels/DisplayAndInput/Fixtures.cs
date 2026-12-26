using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using HvRDP.Channels;
using HvRDP.Memory;

namespace HvRDP.Tests.DisplayAndInput;

internal readonly record struct Layout(int Width, int Height, uint Scale)
{
    internal static Layout Decode(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length != 56 || BinaryPrimitives.ReadUInt32LittleEndian(bytes) != DispChannel.PduTypeMonitorLayout)
            throw new InvalidDataException("Expected a single monitor layout.");
        return new(BinaryPrimitives.ReadInt32LittleEndian(bytes[28..]),
            BinaryPrimitives.ReadInt32LittleEndian(bytes[32..]), BinaryPrimitives.ReadUInt32LittleEndian(bytes[48..]));
    }
}

internal sealed class DisplayProbe
{
    internal readonly DispChannel Display;
    internal readonly List<Layout> Sent = [];
    internal readonly List<uint> Errors = [];
    internal int Signals;
    internal uint Version;
    internal bool Hevc, Limited;

    internal DisplayProbe(bool bind = true)
    {
        Display = new(() => Signals++, Errors.Add, () => (Version, Hevc, Limited));
        if (bind) Open();
    }

    internal void Open(uint id = 1, byte[]? caps = null)
    {
        Display.AcceptChannel(id, bytes => Sent.Add(Layout.Decode(bytes)));
        Display.OnOpen();
        Display.OnDataReceived(caps ?? Caps());
    }

    internal static byte[] Caps(uint monitors = 1, uint a = 8192, uint b = 8192)
    {
        byte[] data = new byte[20];
        BinaryPrimitives.WriteUInt32LittleEndian(data, DispChannel.PduTypeCaps);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(4), data.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(8), monitors);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(12), a);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(16), b);
        return data;
    }

    // OnDataReceived samples the real clock. Read the recorded origin, never sleep to hit a boundary.
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_lastSendTickMs")]
    internal static extern ref ulong LastTick(DispChannel channel);
}

internal static class Offline
{
    internal static HvRdpSessionOptions Options => new()
    {
        VmId = Guid.NewGuid(), EnhancedMode = true, ForceSoftwareRendering = true
    };

    internal static SessionRuntime Connected(ushort flags = 0x1bd, bool ready = true, bool enhanced = true)
    {
        var runtime = new SessionRuntime(Options with { EnhancedMode = enhanced });
        runtime.Run.SetInputFlags(flags);
        runtime.OnConnectedInternal(new(enhanced, enhanced, enhanced, 0));
        if (ready) runtime.PresentDesktop(1920, 1080);
        return runtime;
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_dispChannel")]
    private static extern ref DispChannel? Channel(SessionRuntime runtime);

    internal static DispChannel Display(SessionRuntime runtime) => Channel(runtime)!;

    internal static Task CheckInput(Action<SessionRuntime> check, ushort flags = 0x1bd, bool ready = true, bool enhanced = true)
    {
        return RunAsync().WaitAsync(TimeSpan.FromSeconds(5));

        async Task RunAsync()
        {
            await using var runtime = Connected(flags, ready, enhanced);
            check(runtime);
        }
    }

    internal static OutboundCommand Read(OutboundQueue queue)
    {
        Assert.IsTrue(queue.TryDequeue(out var item));
        Assert.AreEqual(OutboundItem.Operation.Input, item.Kind);
        return item.Input;
    }
}

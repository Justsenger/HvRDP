using System.Reflection;
using System.Threading.Channels;
using HvRDP.Channels;

namespace HvRDP.Tests.DisplayAndInput;

// Adapt the existing private handshake fixture without modifying it or duplicating its packet builders.
// All transport reads use that fixture's in-memory stream. No socket is opened.
internal sealed class MemoryPeer : IDisposable
{
    private static readonly Type s_fixture = typeof(AutoDetectAndEdgeCaseTests);
    private static readonly Type s_stream = s_fixture.GetNestedType("AsyncPipeStream", BindingFlags.NonPublic)!;
    private const BindingFlags StaticMethod = BindingFlags.Static | BindingFlags.NonPublic;
    internal readonly Stream Pipe = (Stream)Activator.CreateInstance(s_stream, nonPublic: true)!;

    internal void Activate(ushort channel, ushort width, ushort height) =>
        s_fixture.GetMethod("Handshake", StaticMethod)!.Invoke(null, [Pipe, channel, width, height, true]);

    internal void OpenGraphics(ushort channel) =>
        s_fixture.GetMethod("OpenGraphics", StaticMethod)!.Invoke(null, [Pipe, channel]);

    internal void Error(uint code)
    {
        var packet = (byte[])s_fixture.GetMethod("ErrorInfo", StaticMethod)!.Invoke(null, [code])!;
        s_stream.GetMethod("Enqueue")!.Invoke(Pipe, [packet]);
    }

    internal void Complete() => s_stream.GetMethod("Complete")!.Invoke(Pipe, null);

    public void Dispose()
    {
        Complete();
        Pipe.Dispose();
    }
}

internal sealed class DisplayObserver : IHvRdpPacketTap
{
    internal readonly Channel<Layout> Sent = Channel.CreateUnbounded<Layout>();
    internal readonly TaskCompletionSource ErrorSeen = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public void OnPacket(HvRdpPacketDirection direction, HvRdpPacketLayer layer, string tag, ReadOnlySpan<byte> payload)
    {
        if (direction == HvRdpPacketDirection.Outbound && tag == DispChannel.DvcChannelName)
            Sent.Writer.TryWrite(Layout.Decode(payload));
        if (direction == HvRdpPacketDirection.Inbound && tag == "SLOWPATH_IO" && payload.Length >= 22 && payload[14] == 0x2f)
            ErrorSeen.TrySetResult();
    }

    public void OnFrameCommitted(long sequence, int width, int height, ReadOnlySpan<byte> pixels) { }
}

using HvRDP.Protocol;
using HvRDP.Transport;

namespace HvRDP.Tests.TransportSecurity;

internal static class OfflineIo
{
    internal static async Task<T> Fails<T>(Task operation) where T : Exception
    {
        try
        {
            await operation.WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (T error)
        {
            return error;
        }
        throw new AssertFailedException($"Expected {typeof(T).Name}, operation completed successfully.");
    }

    internal static async Task<HvRdpProtocolException> Reject(Task operation,
        HvRdpErrorCode expected = HvRdpErrorCode.ProtocolViolation)
    {
        var error = await Fails<HvRdpProtocolException>(operation).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(expected, error.ErrorCode);
        return error;
    }

    internal static Task Close(IAsyncDisposable owner) =>
        owner.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));

    internal static ConnectionRun Open(Stream input, Stream output, IHvRdpPacketTap? tap = null)
    {
        var run = new ConnectionRun(new HvRdpSessionOptions
        {
            VmId = Guid.Parse("86c50305-e31a-476d-88ce-a5ea6131c311"),
            PacketTap = tap
        }, default) { UserId = 1007, IoId = 1003, MessageId = 1005 };
        run.Open((input, output));
        return run;
    }
}

// The read cursor and the write log are independent, including for a single shared stream.
internal sealed class FragmentStream(byte[] input, int maxRead, bool stallAtEnd = false) : MemoryStream
{
    private int _cursor;
    private readonly TaskCompletionSource<int> _pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal TaskCompletionSource Blocked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal int Reads { get; private set; }

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_cursor == input.Length && stallAtEnd)
        {
            Blocked.TrySetResult();
            return new(_pending.Task.WaitAsync(cancellationToken).WaitAsync(TimeSpan.FromSeconds(5)));
        }
        int limit = maxRead == 7 ? Reads % 7 + 1 : maxRead;
        int size = Math.Min(Math.Min(buffer.Length, limit), input.Length - _cursor);
        input.AsSpan(_cursor, size).CopyTo(buffer.Span);
        _cursor += size;
        Reads++;
        return new(size);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _pending.TrySetResult(0);
        base.Dispose(disposing);
    }
}

internal sealed class UpdateLog : IFastPathUpdateSink
{
    internal List<string> Events { get; } = [];
    public void ResetFrame() => Events.Add("reset");
    public void OnPointerHidden() => Events.Add("hidden");
    public void OnPointerDefault() => Events.Add("default");
    public void OnPointerPosition(int x, int y) => Events.Add($"{x},{y}");
    public void OnPointerShape(DecodedPointerImage image) => Assert.Fail("Unexpected pointer shape.");
    public void OnSurfaceFrameMarker(bool isBegin, uint frameId) => Assert.Fail("Unexpected marker.");
    public void OnSurfaceBits(in SurfaceBitsCommand command) => Assert.Fail("Unexpected surface.");
    public void OnLegacyBitmapUpdate(ReadOnlySpan<LegacyBitmapRectUpdate> rectangles) => Assert.Fail("Unexpected bitmap.");
}

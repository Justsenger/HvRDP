namespace HvRDP;

public sealed partial class HvRdpSession
{
    private sealed class NullGpuSubscription : IDisposable, IHvRdpGpuFrameReader
    {
        public HvRdpGpuFrame? TakeLatest() => null;
        public ulong RequestCpu() => 0;
        public void Dispose() { }
    }

    private partial async Task RunSessionAsync(CancellationToken cancellationToken)
    {
        await Task.Yield();
        var info = cancellationToken.IsCancellationRequested
            ? new HvRdpDisconnectInfo(HvRdpErrorCode.Cancelled, 0, null, CancelledByCaller: true)
            : new HvRdpDisconnectInfo(HvRdpErrorCode.InternalError, 0, "Transport runtime not initialized.", CancelledByCaller: false);
        RaiseEventSafely(Disconnected, info);
    }

    private partial IDisposable SubscribeGpuFramesCore(Action onGpuFrameAvailable, out IHvRdpGpuFrameReader reader)
    {
        _ = onGpuFrameAvailable;
        var sub = new NullGpuSubscription();
        reader = sub;
        return sub;
    }
}

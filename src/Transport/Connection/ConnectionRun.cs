using HvRDP.Channels;
using HvRDP.Memory;
using HvRDP.Protocol;

namespace HvRDP.Transport;

// One activation and its channel bindings. No writer or queued bytes survive replacement.
internal sealed class ConnectionRun : IAsyncDisposable
{
    internal HvRdpSessionOptions Options { get; }
    internal CancellationTokenSource Lifetime { get; }
    internal VmConnectTransport Transport { get; private set; } = null!;
    internal ConnectionWriter Writer => Transport.Writer;
    internal TransportReadBuffer Reader { get; } = new();
    internal OutboundQueue Outbound { get; } = new();
    internal StaticChannelMux Channels { get; }
    internal DrdynvcMux Dynamic { get; }
    internal RdpAutoDetect AutoDetect { get; }
    internal IRdpSecurityLayer? Security;
    internal ushort UserId, IoId, MessageId;
    internal uint ShareId, LastError;
    internal int InputFlags, LoginPending;
    internal int ClassicWidth, ClassicHeight;
    internal uint Bandwidth, AverageRtt, BaseRtt;
    internal uint GraphicsVersion, ObservedCodecs;
    internal int LocalScale;
    internal readonly Queue<(uint Version, bool IsConfirm)> CapsEvents = new();
    internal HvRdpQualityMode Quality;
    internal bool QualityChanged;
    private int _disposed;
    private bool _closed;
    private EventWaitHandle? _stop;
    private FbrBasicChannel? _frameBuffer;

    internal void RegisterFrameBuffer(FrameCompositor compositor, Action signal, Action<HvRdpProtocolException> fail)
    {
        _stop = new(false, EventResetMode.ManualReset);
        _frameBuffer = new(compositor, _stop.SafeWaitHandle.DangerousGetHandle(), signal, fail);
        Dynamic.RegisterListener(_frameBuffer);
    }

    internal void Cancel()
    {
        // A local file reader may register its own callback. It must not prevent
        // joining the reader, writer and dispatcher or releasing their resources.
        try { Lifetime.Cancel(); } catch (AggregateException) { }
    }

    internal void Abort()
    {
        try { _stop?.Set(); } catch (ObjectDisposedException) { }
        Transport?.Abort();
    }

    internal ConnectionRun(HvRdpSessionOptions options, CancellationToken stop)
    {
        Options = options;
        ClassicWidth = options.Width;
        ClassicHeight = options.Height;
        Quality = options.Quality;
        Lifetime = CancellationTokenSource.CreateLinkedTokenSource(stop);
        AutoDetect = new(SetMetrics);
        Channels = new(EnqueueRaw, options.PacketTap,
            (id, bytes, show) => Enqueue(new()
            {
                Kind = OutboundItem.Operation.RawChannelWrite, ChannelId = id,
                Payload = bytes, Fragment = true, ShowProtocol = show
            }));
        Dynamic = new(Channels, options.PacketTap)
        {
            EnqueueMessage = (id, dynamicId, bytes) => Enqueue(new()
            {
                Kind = OutboundItem.Operation.DynamicChannelWrite, ChannelId = id,
                DynamicId = dynamicId, Payload = bytes
            })
        };
        Channels.Register(Dynamic);
    }

    internal void Open((Stream Read, Stream Write)? streams)
    {
        if (Transport is not null) throw new InvalidOperationException("Connection already started.");
        Transport = streams is { } pair ? new(pair.Read, pair.Write) : new();
    }

    internal void SetMetrics(uint bandwidth, uint average, uint baseline)
    {
        Volatile.Write(ref Bandwidth, bandwidth);
        Volatile.Write(ref AverageRtt, average);
        Volatile.Write(ref BaseRtt, baseline);
    }

    internal void Activate(DemandActiveInfo demand)
    {
        ClassicWidth = demand.DesktopWidth > 0 ? demand.DesktopWidth : Options.Width;
        ClassicHeight = demand.DesktopHeight > 0 ? demand.DesktopHeight : Options.Height;
        SetInputFlags(demand.ServerSupportsFastPathInput ? demand.ServerInputFlags : (ushort)0);
    }

    internal void SetInputFlags(ushort flags) =>
        Volatile.Write(ref InputFlags, (flags & 0x0028) == 0 ? 0 : flags);

    internal void Acknowledge(uint frameId)
    {
        uint share = Volatile.Read(ref ShareId);
        if (share != 0 && UserId != 0 && IoId != 0)
            EnqueueRaw(IoId, RdpActivationAndPdu.BuildSurfaceFrameAcknowledgeMcsPayload(share, UserId, frameId));
    }

    private void EnqueueRaw(ushort id, byte[] bytes) =>
        Enqueue(new() { Kind = OutboundItem.Operation.RawChannelWrite, ChannelId = id, Payload = bytes });

    private void Enqueue(OutboundItem item)
    {
        if (!Outbound.TryEnqueue(item) && Volatile.Read(ref _disposed) == 0 && !Lifetime.IsCancellationRequested)
            throw new HvRdpProtocolException(HvRdpErrorCode.QuotaExceeded, "Channel send queue is full.");
    }

    internal async ValueTask WriteChannelAsync(OutboundItem item, CancellationToken token)
    {
        if (item.Payload is not { Length: > 0 } bytes || item.ChannelId == 0) return;
        if (item.Kind == OutboundItem.Operation.DynamicChannelWrite)
        {
            foreach (var fragment in DrdynvcMux.Fragment(item.DynamicId, bytes))
                await Write(StaticChannelMux.MakeChunk(fragment, 0, false)).ConfigureAwait(false);
        }
        else if (item.Fragment)
        {
            for (int offset = 0; offset < bytes.Length; offset += StaticChannelMux.ChannelChunkLength)
                await Write(StaticChannelMux.MakeChunk(bytes, offset, item.ShowProtocol)).ConfigureAwait(false);
        }
        else await Write(bytes).ConfigureAwait(false);

        ValueTask Write(byte[] payload) =>
            Writer.WriteMcsSendDataAsync(UserId, item.ChannelId, 0, payload, Security, token);
    }

    internal async Task SendActivationFinalizationAsync(DemandActiveInfo demand, CancellationToken cancellationToken)
    {
        byte[] confirm = RdpActivationAndPdu.BuildConfirmActiveMcsPayload(demand, UserId, Options, Security, wrapWithSecurityLayer: false);
        await Writer.WriteMcsSendDataAsync(UserId, IoId, 0, confirm, Security, cancellationToken).ConfigureAwait(false);

        byte[] sync = RdpActivationAndPdu.BuildSynchronizeMcsPayload(demand.ShareId, UserId, securityLayer: null);
        await Writer.WriteMcsSendDataAsync(UserId, IoId, 0, sync, Security, cancellationToken).ConfigureAwait(false);

        byte[] coop = RdpActivationAndPdu.BuildControlMcsPayload(demand.ShareId, UserId, action: 0x0004, securityLayer: null);
        await Writer.WriteMcsSendDataAsync(UserId, IoId, 0, coop, Security, cancellationToken).ConfigureAwait(false);

        byte[] reqCtrl = RdpActivationAndPdu.BuildControlMcsPayload(demand.ShareId, UserId, action: 0x0001, securityLayer: null);
        await Writer.WriteMcsSendDataAsync(UserId, IoId, 0, reqCtrl, Security, cancellationToken).ConfigureAwait(false);

        byte[] fontList = RdpActivationAndPdu.BuildFontListMcsPayload(demand.ShareId, UserId, securityLayer: null);
        await Writer.WriteMcsSendDataAsync(UserId, IoId, 0, fontList, Security, cancellationToken).ConfigureAwait(false);
    }

    internal void CloseChannels()
    {
        if (_closed) return;
        _closed = true;
        if (!Lifetime.IsCancellationRequested) Cancel();
        Abort();
        Channels.DisconnectAll();
        _frameBuffer?.Dispose();
        _frameBuffer = null;
        _stop?.Dispose();
        _stop = null;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try
        {
            CloseChannels();
            if (Transport is not null) await Transport.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            Outbound.Dispose();
            Lifetime.Dispose();
        }
    }
}

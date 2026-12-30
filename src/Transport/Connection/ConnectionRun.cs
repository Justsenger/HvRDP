using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using HvRDP.Channels;
using HvRDP.Memory;
using HvRDP.Protocol;

namespace HvRDP.Transport;

// One activation and its channel bindings. No writer or queued bytes survive replacement.
internal sealed class ConnectionRun : IAsyncDisposable
{
    internal HvRdpSessionOptions Options { get; }
    internal IHvRdpDiagnosticSink? Diagnostics { get; }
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
    internal int InputFlags, ShareDeactivated;
    // 0 = idle, 1 = login awaiting dispatch, 2 = a frame was also presented before dispatch.
    internal int LoginPending;
    internal int LoginDispatched;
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
    // The outbound loop is the sole consumer and awaits each write before advancing.
    private readonly byte[] _chunk = new byte[StaticChannelMux.ChannelChunkLength + 8];

    internal void RegisterFrameBuffer(FrameCompositor compositor, Action signal, Action<HvRdpProtocolException> fail)
    {
        ObjectDisposedException.ThrowIf(_closed, this);
        if (_stop is not null) throw new InvalidOperationException("Frame buffer already registered.");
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

    internal ConnectionRun(HvRdpSessionOptions options, CancellationToken stop, IHvRdpDiagnosticSink? diagnostics = null)
    {
        Options = options;
        Diagnostics = diagnostics;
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
            })) { EnqueueSmall = EnqueueSmall };
        Dynamic = new(Channels, options.PacketTap)
        {
            EnqueueMessage = (id, dynamicId, bindingToken, bytes) => Enqueue(new()
            {
                Kind = OutboundItem.Operation.DynamicChannelWrite, ChannelId = id,
                DynamicId = dynamicId, DynamicBinding = bindingToken, Payload = bytes
            })
        };
        Channels.Register(Dynamic);
    }

    internal void Open((Stream Read, Stream Write)? streams)
    {
        ObjectDisposedException.ThrowIf(_closed, this);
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
        Volatile.Write(ref ShareDeactivated, 0);
        SetInputFlags(demand.ServerSupportsFastPathInput ? demand.ServerInputFlags : (ushort)0);
    }

    internal void SetInputFlags(ushort flags) =>
        Volatile.Write(ref InputFlags, (flags & 0x0028) == 0 ? 0 : flags);

    internal void Acknowledge(uint frameId)
    {
        uint share = Volatile.Read(ref ShareId);
        if (share != 0 && Volatile.Read(ref ShareDeactivated) == 0 && UserId != 0 && IoId != 0)
        {
            Span<byte> payload = stackalloc byte[22];
            int length = RdpActivationAndPdu.WriteSurfaceFrameAcknowledge(share, UserId, frameId, payload);
            EnqueueSmall(IoId, payload[..length]);
        }
    }

    private void EnqueueSmall(ushort id, ReadOnlySpan<byte> bytes)
    {
        var item = new OutboundItem { Kind = OutboundItem.Operation.RawChannelWrite, ChannelId = id, InlineLength = bytes.Length };
        bytes.CopyTo(item.Inline);
        Enqueue(item);
    }

    private void EnqueueRaw(ushort id, byte[] bytes) =>
        Enqueue(new() { Kind = OutboundItem.Operation.RawChannelWrite, ChannelId = id, Payload = bytes });

    private void Enqueue(OutboundItem item)
    {
        if (item.DynamicBinding == 0 && DrdynvcMux.CurrentDynamicWrite is { Token: not 0 } dyn)
        {
            item.DynamicId = dyn.Id;
            item.DynamicBinding = dyn.Token;
        }
        if (!Outbound.TryEnqueue(item) && Volatile.Read(ref _disposed) == 0 && !Lifetime.IsCancellationRequested)
            throw new HvRdpProtocolException(HvRdpErrorCode.QuotaExceeded, "Channel send queue is full.");
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    internal async ValueTask WriteChannelAsync(OutboundItem item, CancellationToken token)
    {
        if (item.ChannelId == 0 || (item.DynamicBinding != 0 && !Dynamic.IsBindingActive(item.DynamicId, item.DynamicBinding)))
            return;
        if (item.InlineLength != 0)
        {
            // Never transmit a stale-ShareId Slow-Path Data PDU (e.g. frame ack) during DeactivateAll/reactivation.
            if (item.ChannelId == IoId && item.InlineLength >= 10)
            {
                uint activeShare = Volatile.Read(ref ShareId);
                if (Volatile.Read(ref ShareDeactivated) != 0 || activeShare == 0 ||
                    BinaryPrimitives.ReadUInt32LittleEndian(item.Inline[6..10]) != activeShare)
                    return;
            }
            item.Inline[..item.InlineLength].CopyTo(_chunk);
            await Write(_chunk.AsMemory(0, item.InlineLength)).ConfigureAwait(false);
            return;
        }

        if (item.Payload is not { Length: > 0 } bytes) return;
        if (item.Kind == OutboundItem.Operation.DynamicChannelWrite)
        {
            int offset = 0;
            while (offset < bytes.Length)
            {
                if (item.DynamicBinding != 0 && !Dynamic.IsBindingActive(item.DynamicId, item.DynamicBinding))
                    return;
                int length = DrdynvcMux.WriteFragment(item.DynamicId, bytes, ref offset, _chunk.AsSpan(8));
                int count = StaticChannelMux.WriteChunk(_chunk.AsSpan(8, length), 0, false, _chunk);
                await Write(_chunk.AsMemory(0, count)).ConfigureAwait(false);
            }
        }
        else if (item.Fragment)
        {
            for (int offset = 0; offset < bytes.Length; offset += StaticChannelMux.ChannelChunkLength)
            {
                int count = StaticChannelMux.WriteChunk(bytes, offset, item.ShowProtocol, _chunk);
                await Write(_chunk.AsMemory(0, count)).ConfigureAwait(false);
            }
        }
        else await Write(bytes).ConfigureAwait(false);

        ValueTask Write(ReadOnlyMemory<byte> payload) =>
            Writer.WriteMcsSendDataAsync(UserId, item.ChannelId, 0, payload, Security, token);
    }

    internal async Task SendActivationFinalizationAsync(DemandActiveInfo demand, CancellationToken cancellationToken)
    {
        byte[] confirm = RdpActivationAndPdu.BuildConfirmActiveMcsPayload(demand, UserId, Options, Security, wrapWithSecurityLayer: false);
        byte[] sync = RdpActivationAndPdu.BuildSynchronizeMcsPayload(demand.ShareId, UserId, securityLayer: null);
        byte[] coop = RdpActivationAndPdu.BuildControlMcsPayload(demand.ShareId, UserId, action: 0x0004, securityLayer: null);
        byte[] reqCtrl = RdpActivationAndPdu.BuildControlMcsPayload(demand.ShareId, UserId, action: 0x0001, securityLayer: null);
        byte[] fontList = RdpActivationAndPdu.BuildFontListMcsPayload(demand.ShareId, UserId, securityLayer: null);
        await Writer.WriteMcsSendDataBatchAsync(
            UserId, IoId, [confirm, sync, coop, reqCtrl, fontList], Security, cancellationToken).ConfigureAwait(false);
    }

    internal void CloseChannels()
    {
        if (_closed) return;
        _closed = true;
        if (!Lifetime.IsCancellationRequested) Cancel();
        Abort();
        try { Channels.DisconnectAll(); }
        finally
        {
            try { _frameBuffer?.Dispose(); }
            finally
            {
                _frameBuffer = null;
                _stop?.Dispose();
                _stop = null;
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try
        {
            try { CloseChannels(); }
            finally
            {
                if (Transport is not null) await Transport.DisposeAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            Outbound.Dispose();
            Lifetime.Dispose();
        }
    }
}

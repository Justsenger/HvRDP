using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using HvRDP.Protocol;

namespace HvRDP.Transport;

// Every stateful packet encoder shares this gate with raw and fast-path writes.
internal sealed class ConnectionWriter(Func<Stream> getStream) : IDisposable, IAsyncDisposable
{
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly TaskCompletionSource _disposedGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _disposed;
    // Spans are filled only under the gate. Memory remains owned until WriteAsync completes.
    private readonly byte[] _packet = new byte[0x3FFF + 15];

    private async ValueTask EnterWriteLockAsync(CancellationToken callerToken)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            await _disposedGate.Task.ConfigureAwait(false);
            throw new ObjectDisposedException(nameof(ConnectionWriter));
        }
        CancellationTokenSource? linked = null;
        CancellationToken effective = _disposeCts.Token;
        if (callerToken.CanBeCanceled)
        {
            linked = CancellationTokenSource.CreateLinkedTokenSource(callerToken, _disposeCts.Token);
            effective = linked.Token;
        }
        try
        {
            await _writeLock.WaitAsync(effective).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (callerToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(callerToken);
        }
        catch (OperationCanceledException) when (Volatile.Read(ref _disposed) != 0)
        {
            await _disposedGate.Task.ConfigureAwait(false);
            throw new ObjectDisposedException(nameof(ConnectionWriter));
        }
        finally
        {
            linked?.Dispose();
        }

        if (Volatile.Read(ref _disposed) != 0)
        {
            _writeLock.Release();
            await _disposedGate.Task.ConfigureAwait(false);
            throw new ObjectDisposedException(nameof(ConnectionWriter));
        }
    }

    internal async ValueTask WriteClientInfoAsync(ushort user, ushort io, HvRdpSessionOptions options,
        IRdpSecurityLayer? security, CancellationToken token)
    {
        await EnterWriteLockAsync(token).ConfigureAwait(false);
        try
        {
            var stream = getStream();
            var payload = RdpActivationAndPdu.BuildClientInfoMcsPayload(options, security);
            var packet = McsSession.BuildSendDataRequestTpkt(user, io, payload);
            await stream.WriteAsync(packet, token).ConfigureAwait(false);
            await stream.FlushAsync(token).ConfigureAwait(false);
        }
        finally { _writeLock.Release(); }
    }

    public async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken)
    {
        Stream active = getStream();
        await EnterWriteLockAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await active.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
            await active.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>
    /// Atomically wraps <paramref name="clearPayload"/> with the optional security header / Standard RDP Security RC4 cipher
    /// and transmits the MCS <c>SendDataRequest</c> TPKT under <see cref="_writeLock"/> so RC4 cipher state and wire order never diverge.
    /// </summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    internal async ValueTask WriteMcsSendDataAsync(
        ushort userChannelId,
        ushort targetChannelId,
        ushort secFlags,
        ReadOnlyMemory<byte> clearPayload,
        IRdpSecurityLayer? securityLayer,
        CancellationToken cancellationToken)
    {
        Stream active = getStream();
        await EnterWriteLockAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Reserve the longest header. Span.CopyTo also handles a one-byte left shift.
            ReadOnlySpan<byte> payload = clearPayload.Span;
            Span<byte> body = _packet.AsSpan(15);
            if (securityLayer is { IsEncrypted: true })
            {
                int size = securityLayer.WrapSlowPathPayload(secFlags, payload, body);
                payload = body[..size];
            }
            else if (secFlags != 0)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(body, secFlags);
                payload.CopyTo(body[4..]);
                payload = body[..(4 + payload.Length)];
            }
            int length = McsSession.WriteSendDataRequestTpkt(userChannelId, targetChannelId, payload, _packet);
            await active.WriteAsync(_packet.AsMemory(0, length), cancellationToken).ConfigureAwait(false);
            await active.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>
    /// Atomically transmits an ordered sequence of MCS <c>SendDataRequest</c> PDUs under a single <see cref="_writeLock"/> hold
    /// so concurrent outbound channel or ack traffic cannot interleave during activation or reactivation.
    /// </summary>
    internal async ValueTask WriteMcsSendDataBatchAsync(
        ushort userChannelId,
        ushort targetChannelId,
        ReadOnlyMemory<byte>[] clearPayloads,
        IRdpSecurityLayer? securityLayer,
        CancellationToken cancellationToken)
    {
        Stream active = getStream();
        await EnterWriteLockAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            foreach (ReadOnlyMemory<byte> clearPayload in clearPayloads)
            {
                ReadOnlySpan<byte> payload = clearPayload.Span;
                Span<byte> body = _packet.AsSpan(15);
                if (securityLayer is { IsEncrypted: true })
                {
                    int size = securityLayer.WrapSlowPathPayload(0, payload, body);
                    payload = body[..size];
                }
                int length = McsSession.WriteSendDataRequestTpkt(userChannelId, targetChannelId, payload, _packet);
                await active.WriteAsync(_packet.AsMemory(0, length), cancellationToken).ConfigureAwait(false);
            }
            await active.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>
    /// Atomically encodes and encrypts (if Standard RDP Security is active) a FastPath input command under <see cref="_writeLock"/>.
    /// </summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    internal async ValueTask WriteFastPathInputAsync(
        Memory.OutboundCommand cmd,
        IRdpSecurityLayer? securityLayer,
        IHvRdpPacketTap? packetTap,
        CancellationToken cancellationToken)
    {
        Stream active = getStream();
        await EnterWriteLockAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            int length = FastPathCodec.EncodeInputCommand(in cmd, _packet.AsSpan(0, FastPathCodec.MaxInputBytes), securityLayer);
            if (length > 0)
            {
                packetTap?.OnPacket(HvRdpPacketDirection.Outbound, HvRdpPacketLayer.FastPath, "FASTPATH_INPUT", _packet.AsSpan(0, length));
                await active.WriteAsync(_packet.AsMemory(0, length), cancellationToken).ConfigureAwait(false);
                await active.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            await _disposedGate.Task.ConfigureAwait(false);
            return;
        }

        try
        {
            try { _disposeCts.Cancel(); } catch (AggregateException) { }
            await _writeLock.WaitAsync().ConfigureAwait(false);
            try
            {
                Array.Clear(_packet);
            }
            finally
            {
                _writeLock.Dispose();
                _disposeCts.Dispose();
            }
        }
        finally
        {
            _disposedGate.TrySetResult();
        }
    }

    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();
}

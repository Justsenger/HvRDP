using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using HvRDP.Protocol;

namespace HvRDP.Transport;

// Every stateful packet encoder shares this gate with raw and fast-path writes.
internal sealed class ConnectionWriter(Func<Stream> getStream) : IDisposable
{
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    // Spans are filled only under the gate. Memory remains owned until WriteAsync completes.
    private readonly byte[] _packet = new byte[0x3FFF + 15];

    internal async ValueTask WriteClientInfoAsync(ushort user, ushort io, HvRdpSessionOptions options,
        IRdpSecurityLayer? security, CancellationToken token)
    {
        await _writeLock.WaitAsync(token).ConfigureAwait(false);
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
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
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
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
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
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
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

    public void Dispose()
    {
        Array.Clear(_packet);
        _writeLock.Dispose();
    }
}

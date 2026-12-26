using System.Buffers.Binary;
using HvRDP.Protocol;

namespace HvRDP.Transport;

// Every stateful packet encoder shares this gate with raw and fast-path writes.
internal sealed class ConnectionWriter(Func<Stream> getStream) : IDisposable
{
    private readonly SemaphoreSlim _writeLock = new(1, 1);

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
            byte[] tpkt;
            if (securityLayer is { IsEncrypted: true })
            {
                byte[] wrapped = securityLayer.WrapSlowPathPayload(secFlags, clearPayload.Span);
                tpkt = McsSession.BuildSendDataRequestTpkt(userChannelId, targetChannelId, wrapped);
            }
            else if (secFlags != 0)
            {
                byte[] withBasicSec = new byte[4 + clearPayload.Length];
                BinaryPrimitives.WriteUInt16LittleEndian(withBasicSec.AsSpan(0, 2), secFlags);
                BinaryPrimitives.WriteUInt16LittleEndian(withBasicSec.AsSpan(2, 2), 0);
                clearPayload.Span.CopyTo(withBasicSec.AsSpan(4));
                tpkt = McsSession.BuildSendDataRequestTpkt(userChannelId, targetChannelId, withBasicSec);
            }
            else
            {
                tpkt = McsSession.BuildSendDataRequestTpkt(userChannelId, targetChannelId, clearPayload.Span);
            }

            await active.WriteAsync(tpkt, cancellationToken).ConfigureAwait(false);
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
            byte[] fpPdu = FastPathCodec.EncodeInputCommand(in cmd, securityLayer);
            if (fpPdu.Length > 0)
            {
                packetTap?.OnPacket(HvRdpPacketDirection.Outbound, HvRdpPacketLayer.FastPath, "FASTPATH_INPUT", fpPdu);
                await active.WriteAsync(fpPdu, cancellationToken).ConfigureAwait(false);
                await active.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public void Dispose() => _writeLock.Dispose();
}

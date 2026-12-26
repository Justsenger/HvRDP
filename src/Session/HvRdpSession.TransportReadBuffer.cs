using HvRDP.Protocol;
using HvRDP.Transport;

namespace HvRDP;

public sealed partial class HvRdpSession
{
    internal sealed class TransportReadBuffer
    {
        private byte[] _buffer = new byte[65536];
        private int _filled;
        private int _consumed;

        public int UnreadByteCount => _filled - _consumed;

        public void EnsureNoUnreadBytesBeforeTlsUpgrade()
        {
            int unread = _filled - _consumed;
            if (unread != 0)
            {
                throw new HvRdpProtocolException(
                    HvRdpErrorCode.ProtocolViolation,
                    $"Cannot upgrade inner transport to TLS with {unread} unconsumed pre-read bytes after X.224 Connection Confirm.");
            }
        }

        public async Task<ReadOnlyMemory<byte>> ReadNextPduAsync(
            VmConnectTransport transport,
            bool expectTpktOnly,
            CancellationToken cancellationToken)
        {
            var (hdr, frame) = await ReadNextFramedPduAsync(transport, cancellationToken).ConfigureAwait(false);
            if (expectTpktOnly && hdr.Kind != FramedPduKind.Tpkt)
            {
                throw new HvRdpProtocolException(
                    HvRdpErrorCode.ProtocolViolation,
                    "Expected X.224/MCS TPKT PDU during handshake, but received FastPath frame.");
            }
            return frame;
        }

        public async Task<(FramedPduHeader Header, ReadOnlyMemory<byte> Frame)> ReadNextFramedPduAsync(
            VmConnectTransport transport,
            CancellationToken cancellationToken)
        {
            var (hdr, frame) = await TryReadNextFramedPduOrEofAsync(transport, cancellationToken).ConfigureAwait(false);
            if (frame.IsEmpty)
            {
                throw new HvRdpProtocolException(
                    HvRdpErrorCode.ProtocolViolation,
                    "VMMS closed connection unexpectedly before completing RDP PDU.");
            }
            return (hdr, frame);
        }

        public async Task<(FramedPduHeader Header, ReadOnlyMemory<byte> Frame)> TryReadNextFramedPduOrEofAsync(
            VmConnectTransport transport,
            CancellationToken cancellationToken)
        {
            while (true)
            {
                int available = _filled - _consumed;
                if (available > 0)
                {
                    ReadOnlySpan<byte> window = _buffer.AsSpan(_consumed, available);
                    if (TpktFastPathFramer.TryInspectFrame(window, out FramedPduHeader hdr, out HvRdpErrorCode err, out string? msg))
                    {
                        ReadOnlyMemory<byte> slice = _buffer.AsMemory(_consumed, hdr.TotalLength);
                        _consumed += hdr.TotalLength;
                        if (_consumed == _filled)
                        {
                            _consumed = 0;
                            _filled = 0;
                        }
                        return (hdr, slice);
                    }

                    if (err != HvRdpErrorCode.None)
                        throw new HvRdpProtocolException(err, msg ?? "Malformed inbound PDU frame.");
                }

                CompactOrGrow();

                int read = await transport.ReadAsync(_buffer.AsMemory(_filled), cancellationToken).ConfigureAwait(false);
                if (read <= 0)
                {
                    if (_filled - _consumed == 0)
                        return (default, ReadOnlyMemory<byte>.Empty);

                    throw new HvRdpProtocolException(
                        HvRdpErrorCode.ProtocolViolation,
                        "Connection closed mid-PDU with trailing partial bytes.");
                }

                _filled += read;
            }
        }

        private void CompactOrGrow()
        {
            int available = _filled - _consumed;
            if (_consumed > 0 && (_buffer.Length - _filled < 16384))
            {
                if (available > 0)
                    _buffer.AsSpan(_consumed, available).CopyTo(_buffer);
                _filled = available;
                _consumed = 0;
            }

            if (_buffer.Length - _filled < 16384)
            {
                if (_buffer.Length >= HvRdpLimits.MaxPduBytes + 65536)
                {
                    throw new HvRdpProtocolException(
                        HvRdpErrorCode.QuotaExceeded,
                        $"Inbound receive buffer exceeded {HvRdpLimits.MaxPduBytes} bytes without completing a PDU.");
                }

                int nextCap = Math.Min(HvRdpLimits.MaxPduBytes + 65536, _buffer.Length * 2);
                byte[] next = new byte[nextCap];
                if (available > 0)
                    _buffer.AsSpan(_consumed, available).CopyTo(next);
                _buffer = next;
                _filled = available;
                _consumed = 0;
            }
        }
    }
}

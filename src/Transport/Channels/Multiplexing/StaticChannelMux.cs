using System.Buffers.Binary;
using HvRDP.Protocol;

namespace HvRDP.Channels;

/// <summary>
/// Multiplexes and defragments MCS static virtual channels
/// with strict <c>64 MiB</c> per-channel defragmentation quotas and <c>1600</c>-byte chunked outbound framing.
/// </summary>
internal sealed class StaticChannelMux
{
    public const int ChannelChunkLength = 1600;
    public const uint ChannelFlagFirst = 0x00000001u;
    public const uint ChannelFlagLast = 0x00000002u;
    public const uint ChannelFlagShowProtocol = 0x00000010u;
    public const uint ChannelFlagCompressed = 0x00200000u;

    private sealed class BoundChannel(IStaticChannelHandler handler, ushort channelId)
    {
        public IStaticChannelHandler Handler { get; } = handler;
        public ushort ChannelId { get; } = channelId;
        public bool ShowProtocol { get; } = (handler.Options & GccConference.ChannelOptionShowProtocol) != 0;
        public byte[]? ReassemblyBuffer;
        public int DeclaredTotalLength;
        public int ReceivedLength;
        public bool InProgress;
    }

    private readonly List<IStaticChannelHandler> _registered = new(4);
    private readonly Dictionary<ushort, BoundChannel> _byId = new(4);
    private readonly Action<ushort, byte[]> _enqueueRawChannelWrite;
    private readonly IHvRdpPacketTap? _packetTap;

    private readonly Action<ushort, byte[], bool>? _enqueueWhole;
    internal Action<ushort, ReadOnlySpan<byte>>? EnqueueSmall { get; init; }

    public StaticChannelMux(Action<ushort, byte[]> enqueueRawChannelWrite, IHvRdpPacketTap? packetTap = null,
        Action<ushort, byte[], bool>? enqueueWhole = null)
    {
        _enqueueRawChannelWrite = enqueueRawChannelWrite;
        _packetTap = packetTap;
        _enqueueWhole = enqueueWhole;
    }

    public void Register(IStaticChannelHandler handler)
    {
        _registered.Add(handler);
    }

    public StaticChannelDefinition[] GetDefinitions()
    {
        if (_registered.Count == 0)
            return [];

        var defs = new StaticChannelDefinition[_registered.Count];
        for (int i = 0; i < _registered.Count; i++)
            defs[i] = new StaticChannelDefinition(_registered[i].Name, _registered[i].Options);
        return defs;
    }

    private readonly List<ushort> _boundOrder = new(8);

    public void BindServerChannelIds(ReadOnlySpan<ushort> serverChannelIds)
    {
        _byId.Clear();
        _boundOrder.Clear();
        int count = Math.Min(_registered.Count, serverChannelIds.Length);
        for (int i = 0; i < count; i++)
        {
            ushort id = serverChannelIds[i];
            if (id == 0 || _byId.ContainsKey(id))
                continue;

            var handler = _registered[i];
            _byId[id] = new BoundChannel(handler, id);
            _boundOrder.Add(id);
            handler.OnConnected(id);
        }
    }

    internal ReadOnlySpan<ushort> BoundChannelIds => System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_boundOrder);
    internal bool IsChannelBound(ushort channelId) => _byId.ContainsKey(channelId);

    public bool TryProcessChannelData(ushort channelId, ReadOnlySpan<byte> mcsChannelPayload, IRdpSecurityLayer? securityLayer)
    {
        if (!_byId.TryGetValue(channelId, out BoundChannel? ch))
            return false;

        ReadOnlySpan<byte> s = mcsChannelPayload;
        if (securityLayer is { IsEncrypted: true })
        {
            ReadOnlySpan<byte> unwrapped = s;
            if (!securityLayer.TryReadSlowSpan(ref unwrapped, false, out _))
                throw new HvRdpProtocolException(HvRdpErrorCode.SecurityLayerFailed, $"Static channel {ch.Handler.Name} security unwrap failed.");
            s = unwrapped;
        }

        if (s.Length < 8)
            throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, $"Truncated CHANNEL_PDU_HEADER on '{ch.Handler.Name}'.");

        uint totalLen = BinaryPrimitives.ReadUInt32LittleEndian(s[0..4]);
        uint flags = BinaryPrimitives.ReadUInt32LittleEndian(s[4..8]);
        ReadOnlySpan<byte> chunk = s[8..];

        if ((flags & ChannelFlagCompressed) != 0)
            throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, $"Unexpected MPPC compression on static channel '{ch.Handler.Name}'.");

        if (totalLen > HvRdpLimits.MaxDvcReassemblyBytes)
            throw new HvRdpProtocolException(HvRdpErrorCode.QuotaExceeded, $"Static channel '{ch.Handler.Name}' PDU size {totalLen} exceeds {HvRdpLimits.MaxDvcReassemblyBytes}.");

        bool isFirst = (flags & ChannelFlagFirst) != 0;
        bool isLast = (flags & ChannelFlagLast) != 0;

        if (isFirst && isLast)
        {
            ch.InProgress = false;
            ch.ReceivedLength = 0;
            if (chunk.Length != totalLen)
            {
                // Some servers pad trailing bytes or set totalLen <= chunk.Length; enforce chunk.Length >= totalLen.
                if (chunk.Length < totalLen)
                    throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, $"Single-chunk static channel '{ch.Handler.Name}' shorter than totalLen ({chunk.Length} < {totalLen}).");
                chunk = chunk[..(int)totalLen];
            }

            _packetTap?.OnPacket(HvRdpPacketDirection.Inbound, HvRdpPacketLayer.McsChannel, ch.Handler.Name, chunk);
            ch.Handler.OnDataReceived(chunk);
            return true;
        }

        if (isFirst)
        {
            ch.InProgress = true;
            ch.DeclaredTotalLength = (int)totalLen;
            ch.ReceivedLength = 0;
            if (ch.ReassemblyBuffer is null || ch.ReassemblyBuffer.Length < ch.DeclaredTotalLength)
                ch.ReassemblyBuffer = new byte[ch.DeclaredTotalLength];
        }
        else if (!ch.InProgress)
        {
            throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, $"Static channel '{ch.Handler.Name}' continuation arrived without CHANNEL_FLAG_FIRST.");
        }

        if (chunk.Length > ch.DeclaredTotalLength - ch.ReceivedLength)
            throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, $"Static channel '{ch.Handler.Name}' fragments exceed declared total length {ch.DeclaredTotalLength}.");

        chunk.CopyTo(ch.ReassemblyBuffer.AsSpan(ch.ReceivedLength));
        ch.ReceivedLength += chunk.Length;

        if (isLast)
        {
            if (ch.ReceivedLength != ch.DeclaredTotalLength)
                throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, $"Static channel '{ch.Handler.Name}' completed with {ch.ReceivedLength} bytes instead of {ch.DeclaredTotalLength}.");

            ch.InProgress = false;
            ReadOnlySpan<byte> complete = ch.ReassemblyBuffer.AsSpan(0, ch.ReceivedLength);
            _packetTap?.OnPacket(HvRdpPacketDirection.Inbound, HvRdpPacketLayer.McsChannel, ch.Handler.Name, complete);
            ch.Handler.OnDataReceived(complete);
        }

        return true;
    }

    public void SendChannelPdu(ushort channelId, ReadOnlySpan<byte> completePdu)
    {
        bool showProtocol = _byId.TryGetValue(channelId, out BoundChannel? ch) && ch.ShowProtocol;
        string tag = ch?.Handler.Name ?? "vc";
        _packetTap?.OnPacket(HvRdpPacketDirection.Outbound, HvRdpPacketLayer.McsChannel, tag, completePdu);

        if (completePdu.Length <= 56 && EnqueueSmall is { } enqueue)
        {
            Span<byte> packet = stackalloc byte[8 + completePdu.Length];
            WriteChunk(completePdu, 0, showProtocol, packet);
            enqueue(channelId, packet);
            return;
        }

        if (completePdu.Length > ChannelChunkLength && _enqueueWhole != null)
        {
            // Reserve one queue item for a complete message. Never drop the tail of a fragmented PDU.
            _enqueueWhole(channelId, completePdu.ToArray(), showProtocol);
            return;
        }

        for (int offset = 0; offset < completePdu.Length || offset == 0; offset += ChannelChunkLength)
            _enqueueRawChannelWrite(channelId, MakeChunk(completePdu, offset, showProtocol));
    }

    internal static byte[] MakeChunk(ReadOnlySpan<byte> payload, int offset, bool showProtocol)
    {
        byte[] packet = new byte[8 + Math.Min(ChannelChunkLength, payload.Length - offset)];
        WriteChunk(payload, offset, showProtocol, packet);
        return packet;
    }

    internal static int WriteChunk(ReadOnlySpan<byte> payload, int offset, bool showProtocol, Span<byte> packet)
    {
        int take = Math.Min(ChannelChunkLength, payload.Length - offset);
        uint flags = offset == 0 ? ChannelFlagFirst : 0;
        if (offset + take == payload.Length) flags |= ChannelFlagLast;
        if (showProtocol) flags |= ChannelFlagShowProtocol;
        BinaryPrimitives.WriteInt32LittleEndian(packet, payload.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(packet[4..], flags);
        payload.Slice(offset, take).CopyTo(packet[8..]);
        return take + 8;
    }

    public void DisconnectAll()
    {
        foreach (BoundChannel ch in _byId.Values)
        {
            try { ch.Handler.OnDisconnected(); } catch { }
        }
        _byId.Clear();
    }
}

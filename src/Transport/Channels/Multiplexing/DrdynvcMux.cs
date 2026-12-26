using System.Buffers.Binary;
using System.Text;
using HvRDP.Protocol;

namespace HvRDP.Channels;

/// <summary>
/// Dynamic Virtual Channel multiplexer (v1–v3) over static channel <c>drdynvc</c>.
/// Supports <c>CAPS_PDU</c>, <c>CREATE_REQUEST_PDU</c>, <c>DATA_FIRST_PDU</c>, <c>DATA_PDU</c>,
/// <c>COMPRESSED_DATA_FIRST</c>, <c>COMPRESSED_DATA</c>, <c>CLOSE_PDU</c>, and <c>SOFT_SYNC_REQUEST_PDU</c>,
/// enforcing <see cref="HvRdpLimits.MaxConcurrentDvcReassemblies"/> (<c>16</c>) and <see cref="HvRdpLimits.MaxDvcReassemblyBytes"/> (<c>64 MiB</c>).
/// </summary>
internal sealed class DrdynvcMux : IStaticChannelHandler
{
    private const byte CmdCreate = 0x01;
    private const byte CmdDataFirst = 0x02;
    private const byte CmdData = 0x03;
    private const byte CmdClose = 0x04;
    private const byte CmdCapability = 0x05;
    private const byte CmdDataFirstCompressed = 0x06;
    private const byte CmdDataCompressed = 0x07;
    private const byte CmdSoftSyncRequest = 0x08;
    private const byte CmdSoftSyncResponse = 0x09;

    private const int MaxOpenDynamicChannels = 64;

    private sealed class ActiveDvc(uint id, string name, IDynamicChannelInstance instance)
    {
        public uint Id { get; } = id;
        public string Name { get; } = name;
        public IDynamicChannelInstance Instance { get; } = instance;
        public ZgfxDecompressor Decompressor { get; } = new();
        public byte[]? ReassemblyBuffer;
        public int DeclaredLength;
        public int ReceivedLength;
        public bool InReassembly;
    }

    private readonly Dictionary<string, IDynamicChannelListener> _listeners = new(StringComparer.Ordinal);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<uint, ActiveDvc> _channels = new();
    private readonly StaticChannelMux _staticMux;
    internal Action<ushort, uint, byte[]>? EnqueueMessage { get; init; }
    private readonly IHvRdpPacketTap? _packetTap;
    private ushort _staticChannelId;
    private ushort _negotiatedVersion = 3;
    private bool _capsAnswered;
    private int _activeReassemblyCount;

    public DrdynvcMux(StaticChannelMux staticMux, IHvRdpPacketTap? packetTap = null)
    {
        _staticMux = staticMux;
        _packetTap = packetTap;
    }

    public string Name => "drdynvc";
    internal ushort StaticChannelId => _staticChannelId;

    public uint Options =>
        GccConference.ChannelOptionInitialized |
        GccConference.ChannelOptionEncryptRdp |
        GccConference.ChannelOptionCompressRdp;

    public void RegisterListener(IDynamicChannelListener listener)
    {
        _listeners[listener.ChannelName] = listener;
    }

    public void OnConnected(ushort channelId)
    {
        _staticChannelId = channelId;
        _capsAnswered = false;
        _activeReassemblyCount = 0;
    }

    public void OnDisconnected()
    {
        foreach (ActiveDvc ch in _channels.Values)
        {
            try { ch.Instance.OnClose(); } catch { }
        }
        _channels.Clear();
        _staticChannelId = 0;
        _negotiatedVersion = 3;
        _activeReassemblyCount = 0;
        _capsAnswered = false;
    }

    public void OnDataReceived(ReadOnlySpan<byte> pdu)
    {
        if (pdu.IsEmpty)
            return;

        byte hdr = pdu[0];
        byte cbId = (byte)(hdr & 0x03);
        byte sp = (byte)((hdr >> 2) & 0x03);
        byte cmd = (byte)((hdr >> 4) & 0x0F);
        ReadOnlySpan<byte> body = pdu[1..];

        switch (cmd)
        {
            case CmdCapability:
                HandleCapabilityRequest(body);
                break;

            case CmdCreate:
                HandleCreateRequest(cbId, body);
                break;

            case CmdDataFirst:
                HandleDataFirst(cbId, sp, body, compressed: false);
                break;

            case CmdDataFirstCompressed:
                HandleDataFirst(cbId, sp, body, compressed: true);
                break;

            case CmdData:
                HandleData(cbId, body, compressed: false);
                break;

            case CmdDataCompressed:
                HandleData(cbId, body, compressed: true);
                break;

            case CmdClose:
                HandleCloseRequest(cbId, body);
                break;

            case CmdSoftSyncRequest:
                SendSoftSyncResponse();
                break;

            default:
                throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, $"Unsupported drdynvc command 0x{cmd:X2}.");
        }
    }

    public void SendDynamicData(uint dynamicChannelId, ReadOnlySpan<byte> payload)
    {
        if (_staticChannelId == 0)
            return;

        if (_channels.TryGetValue(dynamicChannelId, out ActiveDvc? dvc))
            _packetTap?.OnPacket(HvRdpPacketDirection.Outbound, HvRdpPacketLayer.DynamicChannel, dvc.Name, payload);

        Span<byte> idBuf = stackalloc byte[4];
        byte cbId = WriteVariableUInt(idBuf, dynamicChannelId, out int idBytes);

        int maxSingleData = StaticChannelMux.ChannelChunkLength - (1 + idBytes);
        if (payload.Length <= maxSingleData)
        {
            byte[] packet = new byte[1 + idBytes + payload.Length];
            packet[0] = (byte)((CmdData << 4) | cbId);
            idBuf[..idBytes].CopyTo(packet.AsSpan(1));
            payload.CopyTo(packet.AsSpan(1 + idBytes));
            _staticMux.SendChannelPdu(_staticChannelId, packet);
            return;
        }

        // The session reserves one queue item. Only the writer expands it.
        var message = payload.ToArray();
        ushort binding = _staticChannelId;
        if (EnqueueMessage is { } enqueue)
            enqueue(binding, dynamicChannelId, message);
        else
            foreach (var fragment in Fragment(dynamicChannelId, message))
                _staticMux.SendChannelPdu(binding, fragment);
    }

    internal static IEnumerable<byte[]> Fragment(uint dynamicChannelId, ReadOnlyMemory<byte> payload)
    {
        byte[] idBuf = new byte[4];
        byte cbId = WriteVariableUInt(idBuf, dynamicChannelId, out int idBytes);
        int maxSingleData = StaticChannelMux.ChannelChunkLength - (1 + idBytes);

        // Fragmented DVC write: DATA_FIRST_PDU followed by DATA_PDU chunks
        byte[] lenBuf = new byte[4];
        byte cbLen = WriteVariableUInt(lenBuf, (uint)payload.Length, out int lenBytes);
        int firstHdrLen = 1 + idBytes + lenBytes;
        int firstChunk = StaticChannelMux.ChannelChunkLength - firstHdrLen;

        byte[] firstPkt = new byte[StaticChannelMux.ChannelChunkLength];
        firstPkt[0] = (byte)((CmdDataFirst << 4) | (cbLen << 2) | cbId);
        idBuf.AsSpan(0, idBytes).CopyTo(firstPkt.AsSpan(1));
        lenBuf.AsSpan(0, lenBytes).CopyTo(firstPkt.AsSpan(1 + idBytes));
        payload.Span[..firstChunk].CopyTo(firstPkt.AsSpan(firstHdrLen));
        yield return firstPkt;

        int offset = firstChunk;
        while (offset < payload.Length)
        {
            int take = Math.Min(maxSingleData, payload.Length - offset);
            byte[] nextPkt = new byte[1 + idBytes + take];
            nextPkt[0] = (byte)((CmdData << 4) | cbId);
            idBuf.AsSpan(0, idBytes).CopyTo(nextPkt.AsSpan(1));
            payload.Span.Slice(offset, take).CopyTo(nextPkt.AsSpan(1 + idBytes));
            yield return nextPkt;
            offset += take;
        }
    }

    private void HandleCapabilityRequest(ReadOnlySpan<byte> body)
    {
        if (body.Length < 3)
            throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Truncated drdynvc CAPABILITY_REQUEST_PDU.");

        // body[0] = Pad, body[1..3] = Version
        ushort serverVer = BinaryPrimitives.ReadUInt16LittleEndian(body[1..3]);
        if (serverVer == 0)
            throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "drdynvc CAPABILITY_REQUEST_PDU advertised version 0.");

        _negotiatedVersion = Math.Min(serverVer, (ushort)3);
        if (_negotiatedVersion is 2 or 3 && body.Length < 11)
            throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Truncated drdynvc v2/v3 PriorityCharge fields.");

        SendCapabilityResponse(_negotiatedVersion);
    }

    private void SendCapabilityResponse(ushort version)
    {
        Span<byte> resp = stackalloc byte[4];
        resp[0] = CmdCapability << 4; // 0x50
        resp[1] = 0x00;               // Pad
        BinaryPrimitives.WriteUInt16LittleEndian(resp[2..4], version);
        _capsAnswered = true;
        _staticMux.SendChannelPdu(_staticChannelId, resp);
    }

    private void HandleCreateRequest(byte cbId, ReadOnlySpan<byte> body)
    {
        if (!_capsAnswered)
        {
            _negotiatedVersion = 3;
            SendCapabilityResponse(3);
        }

        if (!TryReadVariableUInt(ref body, cbId, out uint channelId))
            throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Truncated ChannelId in drdynvc CREATE_REQUEST_PDU.");

        int nulIdx = body.IndexOf((byte)0);
        if (nulIdx <= 0 || nulIdx > 255)
            throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Malformed or missing NUL-terminated ChannelName in drdynvc CREATE_REQUEST_PDU.");

        string channelName = Encoding.ASCII.GetString(body[..nulIdx]);

        RetireChannel(channelId);
        // Single-instance listeners share state across opens. A close for the previous
        // ID must no longer reach the same object after the replacement is bound.
        if (_listeners.TryGetValue(channelName, out var shared) && shared is ISingleInstanceChannel)
        {
            foreach (var old in _channels.Values)
                if (string.Equals(old.Name, shared.ChannelName, StringComparison.OrdinalIgnoreCase))
                    RetireChannel(old.Id);
        }

        int creationStatus;
        ActiveDvc? accepted = null;

        if (_channels.Count >= MaxOpenDynamicChannels)
        {
            creationStatus = unchecked((int)0xC0000017); // STATUS_NO_MEMORY
        }
        else if (_listeners.TryGetValue(channelName, out IDynamicChannelListener? listener))
        {
            IDynamicChannelInstance? inst = listener.AcceptChannel(channelId, data => SendDynamicData(channelId, data));
            if (inst is not null)
            {
                accepted = new ActiveDvc(channelId, channelName, inst);
                _channels[channelId] = accepted;
                creationStatus = 0; // STATUS_SUCCESS
            }
            else
            {
                creationStatus = unchecked((int)0xC0000001); // STATUS_UNSUCCESSFUL
            }
        }
        else
        {
            creationStatus = unchecked((int)0xC0000225); // STATUS_NOT_FOUND (same as mstsc)
        }

        Span<byte> idBuf = stackalloc byte[4];
        byte outCbId = WriteVariableUIntWithWidth(idBuf, channelId, cbId, out int idBytes);
        byte[] resp = new byte[1 + idBytes + 4];
        resp[0] = (byte)((CmdCreate << 4) | outCbId);
        idBuf[..idBytes].CopyTo(resp.AsSpan(1));
        BinaryPrimitives.WriteInt32LittleEndian(resp.AsSpan(1 + idBytes, 4), creationStatus);
        _staticMux.SendChannelPdu(_staticChannelId, resp);

        accepted?.Instance.OnOpen();
    }

    private void HandleDataFirst(byte cbId, byte sp, ReadOnlySpan<byte> body, bool compressed)
    {
        if (!TryReadVariableUInt(ref body, cbId, out uint channelId) ||
            !TryReadVariableUInt(ref body, sp, out uint totalLength))
        {
            throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Truncated drdynvc DATA_FIRST_PDU header.");
        }

        if (!_channels.TryGetValue(channelId, out ActiveDvc? dvc))
            return; // Ignore unregistered/closed DVC for Windows Server compatibility

        if (totalLength > HvRdpLimits.MaxDvcReassemblyBytes)
            throw new HvRdpProtocolException(HvRdpErrorCode.QuotaExceeded, $"DVC '{dvc.Name}' DATA_FIRST length {totalLength} exceeds {HvRdpLimits.MaxDvcReassemblyBytes}.");

        ReadOnlySpan<byte> chunk = body;
        if (compressed)
        {
            if (!dvc.Decompressor.TryDecompress(body, out chunk))
                throw new HvRdpProtocolException(HvRdpErrorCode.CodecError, $"ZGFX decompression failed on DVC '{dvc.Name}' DATA_FIRST_COMPRESSED.");
        }

        if (!dvc.InReassembly)
        {
            if (_activeReassemblyCount >= HvRdpLimits.MaxConcurrentDvcReassemblies)
                throw new HvRdpProtocolException(HvRdpErrorCode.QuotaExceeded, $"Concurrent DVC reassemblies exceed {HvRdpLimits.MaxConcurrentDvcReassemblies}.");
            dvc.InReassembly = true;
            _activeReassemblyCount++;
        }

        dvc.DeclaredLength = (int)totalLength;
        dvc.ReceivedLength = 0;

        if (chunk.Length > dvc.DeclaredLength)
            throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, $"DVC '{dvc.Name}' first fragment ({chunk.Length}) exceeds declared total ({dvc.DeclaredLength}).");

        if (chunk.Length == dvc.DeclaredLength)
        {
            dvc.InReassembly = false;
            _activeReassemblyCount = Math.Max(0, _activeReassemblyCount - 1);
            _packetTap?.OnPacket(HvRdpPacketDirection.Inbound, HvRdpPacketLayer.DynamicChannel, dvc.Name, chunk);
            dvc.Instance.OnDataReceived(chunk);
            return;
        }

        if (dvc.ReassemblyBuffer is null || dvc.ReassemblyBuffer.Length < dvc.DeclaredLength)
            dvc.ReassemblyBuffer = new byte[dvc.DeclaredLength];

        chunk.CopyTo(dvc.ReassemblyBuffer);
        dvc.ReceivedLength = chunk.Length;
    }

    private void HandleData(byte cbId, ReadOnlySpan<byte> body, bool compressed)
    {
        if (!TryReadVariableUInt(ref body, cbId, out uint channelId))
            throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Truncated drdynvc DATA_PDU header.");

        if (!_channels.TryGetValue(channelId, out ActiveDvc? dvc))
            return;

        ReadOnlySpan<byte> chunk = body;
        if (compressed)
        {
            if (!dvc.Decompressor.TryDecompress(body, out chunk))
                throw new HvRdpProtocolException(HvRdpErrorCode.CodecError, $"ZGFX decompression failed on DVC '{dvc.Name}' DATA_COMPRESSED.");
        }

        if (!dvc.InReassembly)
        {
            _packetTap?.OnPacket(HvRdpPacketDirection.Inbound, HvRdpPacketLayer.DynamicChannel, dvc.Name, chunk);
            dvc.Instance.OnDataReceived(chunk);
            return;
        }

        if (chunk.Length > dvc.DeclaredLength - dvc.ReceivedLength)
            throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, $"DVC '{dvc.Name}' fragment overflows declared length {dvc.DeclaredLength}.");

        chunk.CopyTo(dvc.ReassemblyBuffer.AsSpan(dvc.ReceivedLength));
        dvc.ReceivedLength += chunk.Length;

        if (dvc.ReceivedLength == dvc.DeclaredLength)
        {
            dvc.InReassembly = false;
            _activeReassemblyCount = Math.Max(0, _activeReassemblyCount - 1);
            ReadOnlySpan<byte> complete = dvc.ReassemblyBuffer.AsSpan(0, dvc.ReceivedLength);
            _packetTap?.OnPacket(HvRdpPacketDirection.Inbound, HvRdpPacketLayer.DynamicChannel, dvc.Name, complete);
            dvc.Instance.OnDataReceived(complete);
        }
    }

    private void RetireChannel(uint channelId)
    {
        if (!_channels.TryRemove(channelId, out ActiveDvc? channel)) return;
        if (channel.InReassembly)
            _activeReassemblyCount = Math.Max(0, _activeReassemblyCount - 1);
        channel.Instance.OnClose();
    }

    private void HandleCloseRequest(byte cbId, ReadOnlySpan<byte> body)
    {
        if (!TryReadVariableUInt(ref body, cbId, out uint channelId))
            throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Truncated drdynvc CLOSE_PDU.");

        RetireChannel(channelId);

        Span<byte> idBuf = stackalloc byte[4];
        byte outCbId = WriteVariableUIntWithWidth(idBuf, channelId, cbId, out int idBytes);
        byte[] resp = new byte[1 + idBytes];
        resp[0] = (byte)((CmdClose << 4) | outCbId);
        idBuf[..idBytes].CopyTo(resp.AsSpan(1));
        _staticMux.SendChannelPdu(_staticChannelId, resp);
    }

    private static byte WriteVariableUIntWithWidth(Span<byte> destination, uint value, byte preferredCbId, out int bytesWritten)
    {
        switch (preferredCbId & 0x03)
        {
            case 0 when value <= 0xFF:
                destination[0] = (byte)value;
                bytesWritten = 1;
                return 0;

            case 1 when value <= 0xFFFF:
                BinaryPrimitives.WriteUInt16LittleEndian(destination[0..2], (ushort)value);
                bytesWritten = 2;
                return 1;

            case 2:
                BinaryPrimitives.WriteUInt32LittleEndian(destination[0..4], value);
                bytesWritten = 4;
                return 2;

            default:
                return WriteVariableUInt(destination, value, out bytesWritten);
        }
    }

    private void SendSoftSyncResponse()
    {
        Span<byte> resp = stackalloc byte[6];
        resp[0] = CmdSoftSyncResponse << 4;
        resp[1] = 0;
        BinaryPrimitives.WriteUInt32LittleEndian(resp[2..6], 0u); // NumberOfTunnels = 0
        _staticMux.SendChannelPdu(_staticChannelId, resp);
    }

    internal static bool TryReadVariableUInt(ref ReadOnlySpan<byte> span, byte cbCode, out uint value)
    {
        value = 0;
        switch (cbCode & 0x03)
        {
            case 0:
                if (span.Length < 1)
                    return false;
                value = span[0];
                span = span[1..];
                return true;

            case 1:
                if (span.Length < 2)
                    return false;
                value = BinaryPrimitives.ReadUInt16LittleEndian(span[0..2]);
                span = span[2..];
                return true;

            case 2:
                if (span.Length < 4)
                    return false;
                value = BinaryPrimitives.ReadUInt32LittleEndian(span[0..4]);
                span = span[4..];
                return true;

            default:
                return false;
        }
    }

    internal static byte WriteVariableUInt(Span<byte> destination, uint value, out int bytesWritten)
    {
        if (value <= 0xFF)
        {
            destination[0] = (byte)value;
            bytesWritten = 1;
            return 0;
        }

        if (value <= 0xFFFF)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(destination[0..2], (ushort)value);
            bytesWritten = 2;
            return 1;
        }

        BinaryPrimitives.WriteUInt32LittleEndian(destination[0..4], value);
        bytesWritten = 4;
        return 2;
    }
}

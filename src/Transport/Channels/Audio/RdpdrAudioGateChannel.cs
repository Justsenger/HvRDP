using System.Text;
using HvRDP.Protocol;
using static System.Buffers.Binary.BinaryPrimitives;

namespace HvRDP.Channels;

/// <summary>Negotiates the core channel required for audio playback, with no device providers.</summary>
internal sealed class RdpdrAudioGateChannel(StaticChannelMux mux) : IStaticChannelHandler
{
    private const ushort Core = 0x4472;
    private const ushort ServerAnnounce = 0x496E, ClientIdConfirm = 0x4343, ClientName = 0x434E;
    private const ushort ServerCapability = 0x5350, ClientCapability = 0x4350, DeviceList = 0x4441;
    private enum Stage { Disconnected, Announce, Capabilities, Confirm, Complete }

    private ushort _channelId;
    private Stage _stage;
    private uint _clientId;

    public string Name => "rdpdr";
    public uint Options => GccConference.ChannelOptionInitialized | GccConference.ChannelOptionEncryptRdp |
                           GccConference.ChannelOptionCompressRdp;

    public void OnConnected(ushort channelId)
    {
        _channelId = channelId;
        _clientId = 0;
        _stage = Stage.Announce;
    }

    public void OnDisconnected()
    {
        _stage = Stage.Disconnected;
        _channelId = 0;
        _clientId = 0;
    }

    public void OnDataReceived(ReadOnlySpan<byte> pdu)
    {
        if (pdu.Length < 4 || ReadUInt16LittleEndian(pdu) != Core)
            return;

        switch (ReadUInt16LittleEndian(pdu[2..]))
        {
            case ServerAnnounce when pdu.Length == 12 &&
                                     ReadUInt16LittleEndian(pdu[4..]) == 1:
                // After logon the desktop can reannounce a different ID on
                // this same channel. Only replace a completed exchange.
                uint id = ReadUInt32LittleEndian(pdu[8..]);
                if (_stage != Stage.Announce && (_stage != Stage.Complete || id == _clientId))
                    return;
                _clientId = id;
                _stage = Stage.Capabilities;
                byte[] confirm = Packet(ClientIdConfirm, 12);
                WriteUInt16LittleEndian(confirm.AsSpan(4), 1);
                WriteUInt16LittleEndian(confirm.AsSpan(6),
                    Math.Clamp(ReadUInt16LittleEndian(pdu[6..]), (ushort)5, (ushort)13));
                WriteUInt32LittleEndian(confirm.AsSpan(8), _clientId);
                mux.SendChannelPdu(_channelId, confirm);
                byte[] name = Packet(ClientName, 28);
                WriteUInt32LittleEndian(name.AsSpan(4), 1);
                WriteUInt32LittleEndian(name.AsSpan(12), 12);
                Encoding.Unicode.GetBytes("HvRDP\0", name.AsSpan(16));
                mux.SendChannelPdu(_channelId, name);
                break;

            case ServerCapability when _stage == Stage.Capabilities && ValidCapabilities(pdu):
                _stage = Stage.Confirm;
                byte[] caps = Packet(ClientCapability, 52);
                WriteUInt16LittleEndian(caps.AsSpan(4), 1);
                WriteUInt16LittleEndian(caps.AsSpan(8), 1);
                WriteUInt16LittleEndian(caps.AsSpan(10), 44);
                WriteUInt32LittleEndian(caps.AsSpan(12), 2);
                mux.SendChannelPdu(_channelId, caps);
                break;

            case ClientIdConfirm when _stage == Stage.Confirm && pdu.Length == 12 &&
                                      ReadUInt16LittleEndian(pdu[4..]) == 1 &&
                                      ReadUInt32LittleEndian(pdu[8..]) == _clientId:
                _stage = Stage.Complete;
                mux.SendChannelPdu(_channelId, Packet(DeviceList, 8));
                break;
        }
    }

    private static bool ValidCapabilities(ReadOnlySpan<byte> pdu)
    {
        if (pdu.Length < 8)
            return false;
        int count = ReadUInt16LittleEndian(pdu[4..]);
        ReadOnlySpan<byte> sets = pdu[8..];
        for (int i = 0; i < count; i++)
        {
            if (sets.Length < 8)
                return false;
            int length = ReadUInt16LittleEndian(sets[2..]);
            if (length < 8 || length > sets.Length)
                return false;
            sets = sets[length..];
        }
        return count != 0 && sets.IsEmpty;
    }

    private static byte[] Packet(ushort type, int size)
    {
        var bytes = new byte[size];
        WriteUInt16LittleEndian(bytes, Core);
        WriteUInt16LittleEndian(bytes.AsSpan(2), type);
        return bytes;
    }
}

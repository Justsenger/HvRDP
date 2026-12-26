namespace HvRDP.Channels;

internal interface IStaticChannelHandler
{
    string Name { get; }
    uint Options { get; }
    void OnConnected(ushort channelId);
    void OnDataReceived(ReadOnlySpan<byte> completePdu);
    void OnDisconnected();
}

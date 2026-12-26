namespace HvRDP.Channels;

internal interface IDynamicChannelInstance
{
    void OnOpen();
    void OnDataReceived(ReadOnlySpan<byte> completePdu);
    void OnClose();
}

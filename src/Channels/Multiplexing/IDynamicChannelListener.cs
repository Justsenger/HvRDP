namespace HvRDP.Channels;

internal interface IDynamicChannelListener
{
    string ChannelName { get; }
    IDynamicChannelInstance? AcceptChannel(uint dynamicChannelId, Action<ReadOnlySpan<byte>> sendCallback);
}

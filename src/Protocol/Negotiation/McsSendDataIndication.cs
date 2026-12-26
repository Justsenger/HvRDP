namespace HvRDP.Protocol;

internal readonly record struct McsSendDataIndication(
    ushort InitiatorUserId,
    ushort ChannelId,
    ReadOnlyMemory<byte> Payload);

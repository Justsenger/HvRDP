namespace HvRDP.Protocol;

internal readonly record struct ParsedSlowPathPdu(
    SlowPathDataPduKind Kind,
    DemandActiveInfo DemandActive,
    uint ErrorInfoCode,
    uint SaveSessionInfoType,
    ReadOnlyMemory<byte> UpdatePayload);

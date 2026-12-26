namespace HvRDP.Protocol;

internal readonly record struct FramedPduHeader(
    FramedPduKind Kind,
    int TotalLength,
    int HeaderLength,
    byte FirstByte);

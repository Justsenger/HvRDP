namespace HvRDP.Protocol;

internal enum SlowPathDataPduKind : byte
{
    None = 0,
    DemandActive = 1,
    DeactivateAll = 2,
    Synchronize = 3,
    Control = 4,
    FontMap = 5,
    Update = 6,
    SetErrorInfo = 7,
    SaveSessionInfo = 8,
    AutoDetectRequest = 9,
    AutoDetectResponse = 10,
    Licensing = 11,
}

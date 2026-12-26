namespace HvRDP.Protocol;

internal readonly record struct X224ConnectionConfirmResult(
    bool IsSuccess,
    uint SelectedProtocol,
    byte NegotiationFlags,
    uint FailureCode);

namespace HvRDP;

public enum HvRdpErrorCode : uint
{
    None = 0,
    Cancelled = 1,
    Timeout = 2,
    VmmsVerificationFailed = 3,
    TlsHandshakeFailed = 4,
    CredSspAuthenticationFailed = 5,
    ProtocolViolation = 6,
    QuotaExceeded = 7,
    SecurityLayerFailed = 8,
    CodecError = 9,
    ChannelError = 10,
    FbrSharedMemoryFailed = 11,
    InternalError = 0xFFFFFFFFu,
}

public sealed class HvRdpProtocolException : Exception
{
    public HvRdpErrorCode ErrorCode { get; }

    public HvRdpProtocolException(HvRdpErrorCode errorCode, string message)
        : base(message)
    {
        ErrorCode = errorCode;
    }

    public HvRdpProtocolException(HvRdpErrorCode errorCode, string message, Exception innerException)
        : base(message, innerException)
    {
        ErrorCode = errorCode;
    }
}

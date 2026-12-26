namespace HvRDP;

/// <summary>
/// Exception thrown internally and surfaced via <see cref="HvRdpErrorCode"/> when protocol validation fails.
/// </summary>
public sealed class HvRdpProtocolException : Exception
{
    /// <summary>Structured error category associated with this failure.</summary>
    public HvRdpErrorCode ErrorCode { get; }

    /// <summary>Initializes a protocol exception with an error code and message.</summary>
    public HvRdpProtocolException(HvRdpErrorCode errorCode, string message)
        : base(message)
    {
        ErrorCode = errorCode;
    }

    /// <summary>Initializes a protocol exception with an error code, message, and inner exception.</summary>
    public HvRdpProtocolException(HvRdpErrorCode errorCode, string message, Exception innerException)
        : base(message, innerException)
    {
        ErrorCode = errorCode;
    }
}

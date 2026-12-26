namespace HvRDP;

/// <summary>
/// High-level error classification for a failed or disconnected <see cref="HvRdpSession"/>.
/// </summary>
public enum HvRdpErrorCode : uint
{
    /// <summary>Clean disconnection without a protocol fault.</summary>
    None = 0,
    /// <summary>Cancelled locally by caller disposal.</summary>
    Cancelled = 1,
    /// <summary>Connection establishment timed out.</summary>
    Timeout = 2,
    /// <summary>Loopback peer failed local <c>vmms.exe</c> process or service ownership verification.</summary>
    VmmsVerificationFailed = 3,
    /// <summary>TLS handshake with VMMS or the guest transport failed.</summary>
    TlsHandshakeFailed = 4,
    /// <summary>CredSSP authentication or public-key binding failed.</summary>
    CredSspAuthenticationFailed = 5,
    /// <summary>Peer sent a malformed or out-of-state protocol unit.</summary>
    ProtocolViolation = 6,
    /// <summary>Peer exceeded memory, surface, or reassembly safety quotas.</summary>
    QuotaExceeded = 7,
    /// <summary>Standard RDP security decryption or MAC verification failed.</summary>
    SecurityLayerFailed = 8,
    /// <summary>Graphics or bitmap decompression failed.</summary>
    CodecError = 9,
    /// <summary>Static or dynamic virtual channel framing failed.</summary>
    ChannelError = 10,
    /// <summary>Basic session shared-memory frame buffer mapping failed.</summary>
    FbrSharedMemoryFailed = 11,
    /// <summary>Unexpected internal runtime fault.</summary>
    InternalError = 0xFFFFFFFFu,
}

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

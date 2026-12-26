namespace HvRDP;

/// <summary>
/// Graphics encoding preference negotiated for an enhanced console session.
/// </summary>
public enum HvRdpQualityMode : byte
{
    /// <summary>Favors low-latency video streaming codecs.</summary>
    FrameRate = 0,
    /// <summary>Balances frame rate and text sharpness.</summary>
    Balanced = 1,
    /// <summary>Favors high-chroma or lossless desktop codecs.</summary>
    Quality = 2,
}

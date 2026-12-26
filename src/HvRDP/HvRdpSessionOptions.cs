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

/// <summary>
/// Configuration for a local Hyper-V VMMS console session.
/// </summary>
public sealed record HvRdpSessionOptions
{
    /// <summary>Target virtual machine identifier.</summary>
    public required Guid VmId { get; init; }
    /// <summary>Requests an enhanced VMBus RDP session when <see langword="true"/>, or a basic frame-buffer session when <see langword="false"/>.</summary>
    public bool EnhancedMode { get; init; }
    /// <summary>Initial desktop width in pixels (`200..8192`).</summary>
    public int Width { get; init; } = 1024;
    /// <summary>Initial desktop height in pixels (`200..8192`).</summary>
    public int Height { get; init; } = 768;
    /// <summary>Initial desktop DPI scale percentage (`100..500`).</summary>
    public uint DesktopScale { get; init; } = 100;
    /// <summary>Initial enhanced graphics quality preference.</summary>
    public HvRdpQualityMode Quality { get; init; } = HvRdpQualityMode.Balanced;
    /// <summary>Enables clipboard redirection in enhanced mode.</summary>
    public bool RedirectClipboard { get; init; } = true;
    /// <summary>Enables streaming file clipboard capabilities in enhanced mode.</summary>
    public bool RedirectFileClipboard { get; init; }
    /// <summary>Enables audio playback redirection in enhanced mode.</summary>
    public bool RedirectAudioOutput { get; init; } = true;
    /// <summary>Enables microphone audio input redirection in enhanced mode.</summary>
    public bool RedirectAudioInput { get; init; } = true;
    /// <summary>Delivers cursor images separately via <see cref="HvRdpSession.CursorChanged"/> instead of compositing them into CPU frames.</summary>
    public bool NativeCursorMode { get; init; } = true;
    /// <summary>Maximum duration allowed for initial session establishment (`(0..120s]`).</summary>
    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(15);
    /// <summary>Optional diagnostic observer for protocol packets and committed frames.</summary>
    public IHvRdpPacketTap? PacketTap { get; init; }
    internal bool ForceSoftwareRendering { get; init; }
    internal bool ForceDisableHevc { get; init; }
    internal bool ForceDisableH264 { get; init; }

    /// <summary>Validates all session options and throws if any value is out of range.</summary>
    public void Validate()
    {
        if (VmId == Guid.Empty)
            throw new ArgumentException("VmId must not be Guid.Empty.", nameof(VmId));
        if (Width < HvRdpLimits.MinDesktopDimension || Width > HvRdpLimits.MaxSurfaceDimension)
            throw new ArgumentOutOfRangeException(nameof(Width), Width, "Width must be in [200..8192].");
        if (Height < HvRdpLimits.MinDesktopDimension || Height > HvRdpLimits.MaxSurfaceDimension)
            throw new ArgumentOutOfRangeException(nameof(Height), Height, "Height must be in [200..8192].");
        if ((long)Width * Height * 4L > HvRdpLimits.MaxFrameBufferBytes)
            throw new ArgumentOutOfRangeException(nameof(Width), "Desktop pixel byte count exceeds frame buffer limit.");
        if (DesktopScale < HvRdpLimits.MinDesktopScale || DesktopScale > HvRdpLimits.MaxDesktopScale)
            throw new ArgumentOutOfRangeException(nameof(DesktopScale), DesktopScale, "DesktopScale must be in [100..500].");
        if (!Enum.IsDefined(Quality))
            throw new ArgumentOutOfRangeException(nameof(Quality), Quality, "Invalid quality mode.");
        if (ConnectTimeout <= TimeSpan.Zero || ConnectTimeout > TimeSpan.FromMinutes(2))
            throw new ArgumentOutOfRangeException(nameof(ConnectTimeout), ConnectTimeout, "ConnectTimeout must be in (0..120s].");
    }
}

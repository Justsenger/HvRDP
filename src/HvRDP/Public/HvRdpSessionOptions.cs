namespace HvRDP;

public enum HvRdpQualityMode : byte
{
    FrameRate = 0,
    Balanced = 1,
    Quality = 2,
}

public sealed record HvRdpSessionOptions
{
    public required Guid VmId { get; init; }
    public bool EnhancedMode { get; init; }
    public int Width { get; init; } = 1024;
    public int Height { get; init; } = 768;
    public uint DesktopScale { get; init; } = 100;
    public HvRdpQualityMode Quality { get; init; } = HvRdpQualityMode.Balanced;
    public bool RedirectClipboard { get; init; } = true;
    public bool RedirectFileClipboard { get; init; }
    public bool RedirectAudioOutput { get; init; } = true;
    public bool RedirectAudioInput { get; init; } = true;
    public bool NativeCursorMode { get; init; } = true;
    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(15);
    public IHvRdpPacketTap? PacketTap { get; init; }
    internal bool ForceSoftwareRendering { get; init; }
    internal bool ForceDisableHevc { get; init; }
    internal bool ForceDisableH264 { get; init; }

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

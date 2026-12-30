namespace HvRDP;

/// <summary>
/// Manages a local Hyper-V VMMS RDP console session for either basic frame-buffer mode or enhanced VMBus mode.
/// All public events are raised outside internal synchronization locks.
/// </summary>
public sealed partial class HvRdpSession : IAsyncDisposable
{
    internal SessionRuntime Runtime { get; }

    // Retained for the offline graphics probe, which binds this method by name.
    internal Graphics.GfxSurfacePipeline? EnsureGfxPipeline() => Runtime.Graphics.EnsurePipeline();

    /// <summary>Initializes a new console session with validated <paramref name="options"/>.</summary>
    public HvRdpSession(HvRdpSessionOptions options)
    {
        Runtime = new SessionRuntime(options);
    }

    /// <summary>Fires once session activation completes.</summary>
    public event Action<HvRdpConnectedInfo>? Connected
    {
        add => Runtime.Connected += value;
        remove => Runtime.Connected -= value;
    }

    /// <summary>Fires when the virtual machine reports interactive desktop logon completion.</summary>
    public event Action? LoginCompleted
    {
        add => Runtime.LoginCompleted += value;
        remove => Runtime.LoginCompleted -= value;
    }

    /// <summary>Fires once when the session terminates.</summary>
    public event Action<HvRdpDisconnectInfo>? Disconnected
    {
        add => Runtime.Disconnected += value;
        remove => Runtime.Disconnected -= value;
    }

    /// <summary>Fires when a new CPU desktop frame is committed.</summary>
    public event Action<HvRdpFrame>? FrameReceived
    {
        add => Runtime.FrameReceived += value;
        remove => Runtime.FrameReceived -= value;
    }

    /// <summary>Fires when the pointer cursor image or visibility changes in native cursor mode.</summary>
    public event Action<HvRdpCursorUpdate>? CursorChanged
    {
        add => Runtime.CursorChanged += value;
        remove => Runtime.CursorChanged -= value;
    }

    /// <summary>Fires when a dynamic display resize request is rejected by the virtual machine.</summary>
    public event Action<uint>? ResizeRejected
    {
        add => Runtime.ResizeRejected += value;
        remove => Runtime.ResizeRejected -= value;
    }

    /// <summary>Fires when local desktop scaling requirements change.</summary>
    public event Action? DesktopScaleModeChanged
    {
        add => Runtime.DesktopScaleModeChanged += value;
        remove => Runtime.DesktopScaleModeChanged -= value;
    }

    /// <summary>Fires when an enhanced <c>rdpgfx</c> capability version is confirmed by the virtual machine.</summary>
    public event Action<uint>? GfxCapsConfirmed
    {
        add => Runtime.GfxCapsConfirmed += value;
        remove => Runtime.GfxCapsConfirmed -= value;
    }

    /// <summary>Fires when a low-frequency structured diagnostic milestone, fallback, or error occurs.</summary>
    public event Action<HvRdpDiagnosticEvent>? DiagnosticReported
    {
        add => Runtime.DiagnosticReported += value;
        remove => Runtime.DiagnosticReported -= value;
    }

    /// <summary>Keyboard, pointer, and display resize sink.</summary>
    public IHvRdpInputSink Input => Runtime.Input;

    /// <summary>Bidirectional clipboard endpoint in enhanced mode, or <see langword="null"/> when disabled.</summary>
    public IHvRdpClipboardEndpoint? Clipboard => Runtime.Clipboard;

    /// <summary>Audio playback endpoint in enhanced mode, or <see langword="null"/> when disabled.</summary>
    public IHvRdpAudioOutputEndpoint? AudioOutput => Runtime.AudioOutput;

    /// <summary>Audio recording endpoint in enhanced mode, or <see langword="null"/> when disabled.</summary>
    public IHvRdpAudioInputEndpoint? AudioInput => Runtime.AudioInput;

    /// <summary>Most recently accepted preference. The server chooses the actual codecs.</summary>
    public HvRdpQualityMode QualityMode => Runtime.QualityMode;

    /// <summary>Updates the preferred enhanced graphics quality mode and renegotiates graphics capabilities.</summary>
    public bool SetQualityMode(HvRdpQualityMode quality) => Runtime.SetQualityMode(quality);

    /// <summary>Confirmed <c>rdpgfx</c> capability version, or <c>0</c> when graphics pipeline extension is inactive.</summary>
    public uint NegotiatedGfxVersion => Runtime.NegotiatedGfxVersion;

    /// <summary>Bitmask of graphics codecs observed during the session.</summary>
    public uint ObservedGfxCodecMask => Runtime.ObservedGfxCodecMask;

    /// <summary>Indicates whether the caller must scale desktop coordinates locally.</summary>
    public bool RequiresLocalDesktopScale => Runtime.RequiresLocalDesktopScale;

    /// <summary>Most recent auto-detected network bandwidth estimate in Kbps.</summary>
    public uint DetectedBandwidthKbps => Runtime.DetectedBandwidthKbps;

    /// <summary>Most recent auto-detected average round-trip time in milliseconds.</summary>
    public uint DetectedAverageRttMs => Runtime.DetectedAverageRttMs;

    /// <summary>Most recent auto-detected base round-trip time in milliseconds.</summary>
    public uint DetectedBaseRttMs => Runtime.DetectedBaseRttMs;

    /// <summary>First negative HRESULT returned by the hardware video decoder, or <see langword="null"/> when none occurred.</summary>
    public int? FirstVideoDecodeHResult => Runtime.FirstVideoDecodeHResult;

    /// <summary>Subscribes to shared Direct3D 11 GPU frame notifications in enhanced mode.</summary>
    public IDisposable SubscribeGpuFrames(Action onGpuFrameAvailable, out IHvRdpGpuFrameReader reader) => Runtime.SubscribeGpuFrames(onGpuFrameAvailable, out reader);

    /// <summary>Subscribes to same-device GPU presentations in enhanced mode.</summary>
    /// <remarks>
    /// The callback can run synchronously and also signals device replacement. Schedule rendering on the
    /// presentation thread and return promptly. Check the device generation before reusing a swap chain.
    /// </remarks>
    public IDisposable SubscribeDirectGpuFrames(Action onGpuFrameAvailable, out IHvRdpDirectGpuFrameReader reader) =>
        Runtime.SubscribeDirectGpuFrames(onGpuFrameAvailable, out reader);

    /// <summary>Captures an immutable lease to the latest desktop frame, synchronizing GPU output to CPU memory if needed.</summary>
    public HvRdpFrame? CaptureFrame() => Runtime.CaptureFrame();

    /// <summary>Begins connecting to the local Hyper-V VMMS listener in the background. May only be called once.</summary>
    public void Start() => Runtime.Start();

    /// <summary>Stops the session and releases all transport, channel, Direct3D 11, and unmanaged frame resources.</summary>
    public ValueTask DisposeAsync() => Runtime.DisposeAsync();
}

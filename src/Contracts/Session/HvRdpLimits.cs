namespace HvRDP;

/// <summary>
/// Protocol, memory, and queue bounds enforced by <see cref="HvRdpSession"/>.
/// </summary>
public static class HvRdpLimits
{
    /// <summary>Loopback IPv4 address of the local Hyper-V VMMS console listener.</summary>
    public const string LoopbackHost = "127.0.0.1";
    /// <summary>TCP port of the local Hyper-V VMMS console listener.</summary>
    public const int VmConnectPort = 2179;

    /// <summary>Minimum supported desktop width or height in pixels.</summary>
    public const int MinDesktopDimension = 200;
    /// <summary>Maximum supported surface width or height in pixels.</summary>
    public const int MaxSurfaceDimension = 8192;
    /// <summary>Minimum supported desktop DPI scale percentage.</summary>
    public const uint MinDesktopScale = 100;
    /// <summary>Maximum supported desktop DPI scale percentage.</summary>
    public const uint MaxDesktopScale = 500;

    /// <summary>Maximum single PDU payload size in bytes.</summary>
    public const int MaxPduBytes = 16 * 1024 * 1024;
    /// <summary>Maximum decompressed ZGFX frame payload size in bytes.</summary>
    public const int MaxZgfxOutputBytes = 64 * 1024 * 1024;
    /// <summary>Maximum dynamic virtual channel reassembly buffer size in bytes.</summary>
    public const int MaxDvcReassemblyBytes = 64 * 1024 * 1024;
    /// <summary>Maximum concurrent in-flight dynamic virtual channel reassemblies.</summary>
    public const int MaxConcurrentDvcReassemblies = 16;

    /// <summary>Maximum active graphics surfaces per session.</summary>
    public const int MaxGfxSurfaces = 64;
    /// <summary>Maximum single BGRA32 desktop frame buffer size in bytes.</summary>
    public const int MaxFrameBufferBytes = (64 * 1024 * 1024) - 64;
    /// <summary>Maximum combined pixel count across allocated graphics surfaces.</summary>
    public const long MaxTotalSurfacePixels = 128L * 1024 * 1024;
    /// <summary>Maximum combined byte budget across allocated graphics surfaces.</summary>
    public const long MaxTotalSurfaceBytes = 512L * 1024 * 1024;
    /// <summary>Maximum combined byte budget for graphics bitmap caches.</summary>
    public const long MaxBitmapCacheBytes = 128L * 1024 * 1024;
    /// <summary>Maximum slot count in the graphics bitmap cache.</summary>
    public const int MaxBitmapCacheSlots = 40960;

    /// <summary>Maximum total byte size of a multi-format clipboard snapshot.</summary>
    public const int MaxClipboardSnapshotBytes = 32 * 1024 * 1024;
    /// <summary>Maximum byte size of a single non-file clipboard format payload.</summary>
    public const int MaxClipboardItemBytes = 16 * 1024 * 1024;
    /// <summary>Maximum number of entries in a clipboard file descriptor list.</summary>
    public const int MaxFileDescriptorEntries = 4096;
    /// <summary>Wire size in bytes of a single <c>FILEDESCRIPTORW</c> entry.</summary>
    public const int FileDescriptorEntryBytes = 592;
    /// <summary>Maximum byte count requested or served in a single file range chunk.</summary>
    public const int MaxFileChunkBytes = 1024 * 1024;
    /// <summary>Maximum concurrent remote clipboard file stream requests.</summary>
    public const int MaxConcurrentFileStreams = 32;

    /// <summary>Maximum cursor width or height in pixels.</summary>
    public const int MaxCursorDimension = 384;

    /// <summary>Minimum supported audio sample rate in Hz.</summary>
    public const uint MinAudioSampleRate = 8000;
    /// <summary>Maximum supported audio sample rate in Hz.</summary>
    public const uint MaxAudioSampleRate = 96000;
    /// <summary>Maximum supported audio channel count.</summary>
    public const int MaxAudioChannels = 2;
    /// <summary>Maximum single audio packet byte size.</summary>
    public const int MaxAudioPacketBytes = 1024 * 1024;
    /// <summary>Maximum queued audio playback packets.</summary>
    public const int MaxAudioOutputQueueCount = 256;
    /// <summary>Maximum queued audio playback bytes.</summary>
    public const int MaxAudioOutputQueueBytes = 4 * 1024 * 1024;
    /// <summary>Maximum queued audio input packets.</summary>
    public const int MaxAudioInputQueueCount = 64;
    /// <summary>Maximum queued audio input bytes.</summary>
    public const int MaxAudioInputQueueBytes = 1024 * 1024;

    /// <summary>Capacity of the outbound input command queue.</summary>
    public const int InputQueueCapacity = 256;
    /// <summary>Slot count in the unmanaged CPU frame lease pool.</summary>
    public const int FramePoolSlots = 4;
    /// <summary>Slot count in the shared Direct3D 11 GPU texture ring.</summary>
    public const int GpuTexturePoolSlots = 4;
    /// <summary>Maximum hold duration in milliseconds while waiting for replacement desktop mapping after resize.</summary>
    public const int ResizeGateTimeoutMs = 800;
    /// <summary>Minimum interval in milliseconds between consecutive display layout PDUs.</summary>
    public const int DispThrottleIntervalMs = 200;
}

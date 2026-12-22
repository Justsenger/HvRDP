namespace HvRDP;

public static class HvRdpLimits
{
    public const string LoopbackHost = "127.0.0.1";
    public const int VmConnectPort = 2179;

    public const int MinDesktopDimension = 200;
    public const int MaxSurfaceDimension = 8192;
    public const uint MinDesktopScale = 100;
    public const uint MaxDesktopScale = 500;

    public const int MaxPduBytes = 16 * 1024 * 1024;
    public const int MaxZgfxOutputBytes = 64 * 1024 * 1024;
    public const int MaxDvcReassemblyBytes = 64 * 1024 * 1024;
    public const int MaxConcurrentDvcReassemblies = 16;

    public const int MaxGfxSurfaces = 64;
    public const int MaxFrameBufferBytes = (64 * 1024 * 1024) - 64;
    public const long MaxTotalSurfacePixels = 128L * 1024 * 1024;
    public const long MaxTotalSurfaceBytes = 512L * 1024 * 1024;
    public const long MaxBitmapCacheBytes = 128L * 1024 * 1024;
    public const int MaxBitmapCacheSlots = 40960;

    public const int MaxClipboardSnapshotBytes = 32 * 1024 * 1024;
    public const int MaxClipboardItemBytes = 16 * 1024 * 1024;
    public const int MaxFileDescriptorEntries = 4096;
    public const int FileDescriptorEntryBytes = 592;
    public const int MaxFileChunkBytes = 1024 * 1024;
    public const int MaxConcurrentFileStreams = 32;

    public const int MaxCursorDimension = 384;

    public const uint MinAudioSampleRate = 8000;
    public const uint MaxAudioSampleRate = 96000;
    public const int MaxAudioChannels = 2;
    public const int MaxAudioPacketBytes = 1024 * 1024;
    public const int MaxAudioOutputQueueCount = 256;
    public const int MaxAudioOutputQueueBytes = 4 * 1024 * 1024;
    public const int MaxAudioInputQueueCount = 64;
    public const int MaxAudioInputQueueBytes = 1024 * 1024;

    public const int InputQueueCapacity = 256;
    public const int FramePoolSlots = 4;
    public const int GpuTexturePoolSlots = 4;
    public const int ResizeGateTimeoutMs = 800;
    public const int DispThrottleIntervalMs = 200;
}

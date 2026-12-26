namespace HvRDP.Protocol;

internal readonly record struct DemandActiveInfo(
    uint ShareId,
    int DesktopWidth,
    int DesktopHeight,
    bool ServerSupportsUnicodeInput,
    bool ServerSupportsRelativePointer,
    bool ServerSupportsFastPathInput,
    bool ServerSupportsRefreshRect,
    bool ServerSupportsSuppressOutput,
    ushort ColorPointerCacheSize,
    ushort NewPointerCacheSize,
    ushort ServerInputFlags = 0x013D,
    ulong ServerCapabilityMask = 0xFFFFFFFFFFFFFFFFUL,
    ushort ServerLargePointerFlags = 0x0003,
    uint ServerMultifragMaxRequestSize = 0);

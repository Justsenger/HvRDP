namespace HvRDP.Graphics;

internal static class RdpgfxCapsFlags
{
    public const uint ThinClient = 0x00000001u;
    public const uint SmallCache = 0x00000002u;
    public const uint Avc420Enabled = 0x00000010u;
    public const uint AvcDisabled = 0x00000020u;
    public const uint AvcThinClient = 0x00000040u;
    public const uint ScaledMapDisable = 0x00000080u;
    public const uint ScpDisable = 0x00000100u;
    public const uint HevcEnable = 0x00000400u;
    public const uint AvcMmEnable = 0x00000800u;
    public const uint HevcI444 = 0x00002000u;
}

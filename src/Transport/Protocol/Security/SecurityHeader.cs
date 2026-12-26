namespace HvRDP.Protocol;

internal static class SecurityHeader
{
    public const ushort SecEncrypt = 0x0008;
    public const ushort SecInfoPkt = 0x0040;
    public const ushort SecLicensePkt = 0x0080;
    public const ushort SecLicenseEncryptCs = 0x0200;
    public const ushort SecSecureChecksum = 0x0800;
    public const ushort SecAutodetectReq = 0x1000;
    public const ushort SecAutodetectRsp = 0x2000;
    public const ushort SecHeartbeat = 0x4000;
}

namespace HvRDP.Protocol;

internal readonly record struct ServerGccConferenceInfo(
    uint ServerRdpVersion,
    uint EarlyCapabilityFlags,
    ushort IoChannelId,
    ushort[] StaticChannelIds,
    uint EncryptionMethod,
    uint EncryptionLevel,
    byte[] ServerRandom,
    byte[] ServerCertificateBlob,
    ushort MessageChannelId = 0)
{
    public bool SkipChannelJoinSupported => (EarlyCapabilityFlags & 0x00000008u) != 0;
}

using System.Buffers.Binary;

namespace HvRDP.Protocol;

internal static class LicensePreamble
{
    public const byte MsgLicenseRequest = 0x01;
    public const byte MsgPlatformChallenge = 0x02;
    public const byte MsgNewLicense = 0x03;
    public const byte MsgUpgradeLicense = 0x04;
    public const byte MsgNewLicenseRequest = 0x13;
    public const byte MsgPlatformChallengeResponse = 0x15;
    public const byte MsgErrorAlert = 0xFF;

    public const byte PreambleVersion20 = 0x02;
    public const byte PreambleVersion30 = 0x03;
    public const byte ExtendedErrorMsgSupported = 0x80;

    public static bool IsValidServerLicensingPreamble(ReadOnlySpan<byte> body)
    {
        if (body.Length < 4)
            return false;

        byte msgType = body[0];
        if (msgType is not (MsgLicenseRequest or MsgPlatformChallenge or MsgNewLicense or MsgUpgradeLicense or MsgErrorAlert))
            return false;

        byte version = (byte)(body[1] & 0x0F);
        if (version is not (PreambleVersion20 or PreambleVersion30))
            return false;

        ushort msgSize = BinaryPrimitives.ReadUInt16LittleEndian(body[2..4]);
        return msgSize >= 4 && msgSize <= body.Length;
    }
}

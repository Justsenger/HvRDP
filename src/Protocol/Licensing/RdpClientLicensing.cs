using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace HvRDP.Protocol;

/// <summary>
/// Sans-I/O Remote Desktop Protocol: Licensing Extension client state machine.
/// Supports desktop Windows <c>ERROR_ALERT (STATUS_VALID_CLIENT)</c> fast-path as well as full 4-way
/// RSA/RC4/Salted-MAC licensing handshakes (<c>LICENSE_REQUEST 0x01</c> → <c>CLIENT_NEW_LICENSE_REQUEST 0x13</c> →
/// <c>PLATFORM_CHALLENGE 0x02</c> → <c>CLIENT_PLATFORM_CHALLENGE_RESPONSE 0x15</c> →
/// <c>NEW_LICENSE 0x03</c> / <c>UPGRADE_LICENSE 0x04</c> / <c>ERROR_ALERT 0xFF</c>) required by Linux <c>xrdp</c>
/// and Windows Server Remote Desktop Session Host (RDSH).
/// </summary>
internal sealed partial class RdpClientLicensing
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

    public const ushort BbAnyBlob = 0x0000;
    public const ushort BbDataBlob = 0x0001;
    public const ushort BbRandomBlob = 0x0002;
    public const ushort BbCertificateBlob = 0x0003;
    public const ushort BbErrorBlob = 0x0004;
    public const ushort BbEncryptedDataBlob = 0x0009;
    public const ushort BbKeyExchgAlgBlob = 0x000D;
    public const ushort BbScopeBlob = 0x000E;
    public const ushort BbClientUserNameBlob = 0x000F;
    public const ushort BbClientMachineNameBlob = 0x0010;

    public const uint KeyExchangeAlgRsa = 0x00000001u;
    public const uint PlatformIdWinNtPost52Microsoft = 0x04010000u;

    public const ushort PlatformChallengeResponseVersion = 0x0100;
    public const ushort OtherPlatformChallengeType = 0xFF00;
    public const ushort LicenseDetailDetail = 0x0003;

    public const uint StatusValidClient = 0x00000007u;

    public const uint StTotalAbort = 0x00000001u;
    public const uint StNoTransition = 0x00000002u;
    public const uint StResetPhaseToStart = 0x00000003u;
    public const uint StResendLastMessage = 0x00000004u;

    private static ReadOnlySpan<byte> Pad1 =>
    [
        0x36, 0x36, 0x36, 0x36, 0x36, 0x36, 0x36, 0x36, 0x36, 0x36,
        0x36, 0x36, 0x36, 0x36, 0x36, 0x36, 0x36, 0x36, 0x36, 0x36,
        0x36, 0x36, 0x36, 0x36, 0x36, 0x36, 0x36, 0x36, 0x36, 0x36,
        0x36, 0x36, 0x36, 0x36, 0x36, 0x36, 0x36, 0x36, 0x36, 0x36,
    ];

    private static ReadOnlySpan<byte> Pad2 =>
    [
        0x5C, 0x5C, 0x5C, 0x5C, 0x5C, 0x5C, 0x5C, 0x5C, 0x5C, 0x5C,
        0x5C, 0x5C, 0x5C, 0x5C, 0x5C, 0x5C, 0x5C, 0x5C, 0x5C, 0x5C,
        0x5C, 0x5C, 0x5C, 0x5C, 0x5C, 0x5C, 0x5C, 0x5C, 0x5C, 0x5C,
        0x5C, 0x5C, 0x5C, 0x5C, 0x5C, 0x5C, 0x5C, 0x5C, 0x5C, 0x5C,
        0x5C, 0x5C, 0x5C, 0x5C, 0x5C, 0x5C, 0x5C, 0x5C,
    ];

    private enum Phase
    {
        Initial = 0,
        NewRequestSent = 1,
        ChallengeResponseSent = 2,
        Completed = 3,
        Aborted = 4,
    }

    private readonly byte[] _fallbackServerCertBlob;
    private readonly byte[]? _clientRandomOverride;
    private readonly byte[]? _preMasterOverride;
    private readonly string _clientUserName;
    private readonly string _clientMachineName;

    private readonly byte[] _clientRandom = new byte[32];
    private readonly byte[] _serverRandom = new byte[32];
    private readonly byte[] _preMasterSecret = new byte[48];
    private readonly byte[] _macSaltKey = new byte[16];
    private readonly byte[] _licensingEncryptionKey = new byte[16];
    private readonly byte[] _hardwareId = new byte[20];

    private Phase _phase;
    private byte[]? _lastSentPdu;

    public RdpClientLicensing(
        ReadOnlySpan<byte> fallbackServerCertificateBlob = default,
        string? clientMachineName = null,
        string? clientUserName = null,
        ReadOnlySpan<byte> clientRandomOverride = default,
        ReadOnlySpan<byte> preMasterSecretOverride = default)
    {
        _fallbackServerCertBlob = fallbackServerCertificateBlob.IsEmpty ? [] : fallbackServerCertificateBlob.ToArray();
        _clientMachineName = SanitizeAsciiName(clientMachineName ?? Environment.MachineName, fallback: "HVRDP", maxChars: 31);
        _clientUserName = SanitizeAsciiName(clientUserName, fallback: "username", maxChars: 63);
        _clientRandomOverride = clientRandomOverride.Length == 32 ? clientRandomOverride.ToArray() : null;
        _preMasterOverride = preMasterSecretOverride.Length == 48 ? preMasterSecretOverride.ToArray() : null;
    }

    public bool IsCompleted => _phase == Phase.Completed;

    public ReadOnlySpan<byte> MacSaltKey => _macSaltKey;

    public ReadOnlySpan<byte> LicensingEncryptionKey => _licensingEncryptionKey;

    public ReadOnlySpan<byte> HardwareId => _hardwareId;

    /// <summary>
    /// Validates whether an unwrapped payload begins with a structurally valid Server-to-Client
    /// <c>LICENSE_PREAMBLE</c> .
    /// </summary>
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

    /// <summary>
    /// Processes an unwrapped Server-to-Client licensing PDU and optionally produces a Client-to-Server licensing PDU
    /// (without RDP security header).
    /// </summary>
    public bool TryProcessServerPacket(
        ReadOnlySpan<byte> licensingPdu,
        out byte[]? responsePdu,
        out bool isCompleted)
    {
        responsePdu = null;
        isCompleted = false;

        if (_phase == Phase.Aborted || !IsValidServerLicensingPreamble(licensingPdu))
            return false;

        byte msgType = licensingPdu[0];
        ushort msgSize = BinaryPrimitives.ReadUInt16LittleEndian(licensingPdu[2..4]);
        ReadOnlySpan<byte> s = licensingPdu.Slice(4, msgSize - 4);

        switch (msgType)
        {
            case MsgLicenseRequest:
                return HandleLicenseRequest(s, out responsePdu);

            case MsgPlatformChallenge:
                return HandlePlatformChallenge(s, out responsePdu);

            case MsgNewLicense:
            case MsgUpgradeLicense:
                return HandleNewOrUpgradeLicense(s, out isCompleted);

            case MsgErrorAlert:
                return HandleErrorAlert(s, out responsePdu, out isCompleted);

            default:
                return false;
        }
    }

    internal static void DeriveLicensingKeysAndHwid(
        ReadOnlySpan<byte> preMaster48,
        ReadOnlySpan<byte> clientRandom32,
        ReadOnlySpan<byte> serverRandom32,
        string clientMachineName,
        Span<byte> outMacSaltKey16,
        Span<byte> outLicensingEncKey16,
        Span<byte> outHwid20)
    {
        // MasterSecret = SaltedHash(PreMasterSecret, "A"|"BB"|"CCC", ClientRandom, ServerRandom)
        Span<byte> masterSecret = stackalloc byte[48];
        SaltedHash(preMaster48, "A"u8, clientRandom32, serverRandom32, masterSecret[0..16]);
        SaltedHash(preMaster48, "BB"u8, clientRandom32, serverRandom32, masterSecret[16..32]);
        SaltedHash(preMaster48, "CCC"u8, clientRandom32, serverRandom32, masterSecret[32..48]);

        // SessionKeyBlob = SaltedHash(MasterSecret, "A"|"BB"|"CCC", ServerRandom, ClientRandom) (note reversed random order!)
        Span<byte> sessionKeyBlob = stackalloc byte[48];
        SaltedHash(masterSecret, "A"u8, serverRandom32, clientRandom32, sessionKeyBlob[0..16]);
        SaltedHash(masterSecret, "BB"u8, serverRandom32, clientRandom32, sessionKeyBlob[16..32]);
        SaltedHash(masterSecret, "CCC"u8, serverRandom32, clientRandom32, sessionKeyBlob[32..48]);

        sessionKeyBlob[0..16].CopyTo(outMacSaltKey16);

        // LicensingEncryptionKey = MD5(SessionKeyBlob[16..32] + ClientRandom + ServerRandom)
        using (var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5))
        {
            md5.AppendData(sessionKeyBlob[16..32]);
            md5.AppendData(clientRandom32);
            md5.AppendData(serverRandom32);
            _ = md5.TryGetHashAndReset(outLicensingEncKey16, out _);
        }

        // HardwareId = uint32LE(PlatformId) + MD5(ASCII(clientMachineName))
        BinaryPrimitives.WriteUInt32LittleEndian(outHwid20[0..4], PlatformIdWinNtPost52Microsoft);
        byte[] hostBytes = Encoding.ASCII.GetBytes(clientMachineName);
        _ = MD5.TryHashData(hostBytes, outHwid20[4..20], out _);
    }

    internal static void ComputeLicenseMac(ReadOnlySpan<byte> macSaltKey16, ReadOnlySpan<byte> data, Span<byte> outMac16)
    {
        Span<byte> lenLe = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(lenLe, (uint)data.Length);

        Span<byte> sha1Digest = stackalloc byte[20];
        using (var sha1 = IncrementalHash.CreateHash(HashAlgorithmName.SHA1))
        {
            sha1.AppendData(macSaltKey16);
            sha1.AppendData(Pad1);
            sha1.AppendData(lenLe);
            sha1.AppendData(data);
            _ = sha1.TryGetHashAndReset(sha1Digest, out _);
        }

        using (var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5))
        {
            md5.AppendData(macSaltKey16);
            md5.AppendData(Pad2);
            md5.AppendData(sha1Digest);
            _ = md5.TryGetHashAndReset(outMac16, out _);
        }
    }

    internal static byte[] TransformRc4WithLicenseKey(ReadOnlySpan<byte> key16, ReadOnlySpan<byte> input)
    {
        byte[] output = input.ToArray();
        Span<byte> s = stackalloc byte[256];
        for (int k = 0; k < 256; k++)
            s[k] = (byte)k;

        int j = 0;
        for (int i = 0; i < 256; i++)
        {
            j = (j + s[i] + key16[i % key16.Length]) & 0xFF;
            (s[i], s[j]) = (s[j], s[i]);
        }

        int ri = 0;
        int rj = 0;
        for (int idx = 0; idx < output.Length; idx++)
        {
            ri = (ri + 1) & 0xFF;
            byte si = s[ri];
            rj = (rj + si) & 0xFF;
            byte sj = s[rj];
            s[ri] = sj;
            s[rj] = si;
            output[idx] ^= s[(si + sj) & 0xFF];
        }

        return output;
    }

    private static void SaltedHash(
        ReadOnlySpan<byte> salt48,
        ReadOnlySpan<byte> label,
        ReadOnlySpan<byte> salt1_32,
        ReadOnlySpan<byte> salt2_32,
        Span<byte> outMd5_16)
    {
        Span<byte> sha1Digest = stackalloc byte[20];
        using (var sha1 = IncrementalHash.CreateHash(HashAlgorithmName.SHA1))
        {
            sha1.AppendData(label);
            sha1.AppendData(salt48);
            sha1.AppendData(salt1_32);
            sha1.AppendData(salt2_32);
            _ = sha1.TryGetHashAndReset(sha1Digest, out _);
        }

        using (var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5))
        {
            md5.AppendData(salt48);
            md5.AppendData(sha1Digest);
            _ = md5.TryGetHashAndReset(outMd5_16, out _);
        }
    }

    private static void WritePreamble(Span<byte> dst, byte msgType, ushort msgSize)
    {
        dst[0] = msgType;
        dst[1] = PreambleVersion30 | ExtendedErrorMsgSupported;
        BinaryPrimitives.WriteUInt16LittleEndian(dst[2..4], msgSize);
    }

    private static bool TryReadBinaryBlob(ref ReadOnlySpan<byte> s, out ushort blobType, out ReadOnlySpan<byte> blobData)
    {
        blobType = 0;
        blobData = default;
        if (s.Length < 4)
            return false;

        blobType = BinaryPrimitives.ReadUInt16LittleEndian(s[0..2]);
        ushort blobLen = BinaryPrimitives.ReadUInt16LittleEndian(s[2..4]);
        if (s.Length < 4 + blobLen)
            return false;

        blobData = s.Slice(4, blobLen);
        s = s[(4 + blobLen)..];
        return true;
    }

    private static int WriteBinaryBlob(Span<byte> dst, ushort blobType, ReadOnlySpan<byte> data)
    {
        BinaryPrimitives.WriteUInt16LittleEndian(dst[0..2], blobType);
        BinaryPrimitives.WriteUInt16LittleEndian(dst[2..4], checked((ushort)data.Length));
        data.CopyTo(dst[4..]);
        return 4 + data.Length;
    }

    private static byte[] BuildNullTerminatedAscii(string value)
    {
        byte[] bytes = new byte[value.Length + 1];
        Encoding.ASCII.GetBytes(value.AsSpan(), bytes.AsSpan(0, value.Length));
        bytes[^1] = 0;
        return bytes;
    }

    private static string SanitizeAsciiName(string? raw, string fallback, int maxChars)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return fallback;

        Span<char> buf = stackalloc char[Math.Min(raw.Length, maxChars)];
        int n = 0;
        for (int i = 0; i < raw.Length && n < buf.Length; i++)
        {
            char c = raw[i];
            if (c is >= (char)0x20 and <= (char)0x7E)
                buf[n++] = c;
        }

        return n > 0 ? new string(buf[..n]) : fallback;
    }
}

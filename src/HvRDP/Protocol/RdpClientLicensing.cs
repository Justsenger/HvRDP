using System.Buffers.Binary;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using HvRDP.Security;

namespace HvRDP.Protocol;

/// <summary>
/// Sans-I/O Remote Desktop Protocol: Licensing Extension (<c>MS-RDPELE</c>) client state machine.
/// Supports desktop Windows <c>ERROR_ALERT (STATUS_VALID_CLIENT)</c> fast-path as well as full 4-way
/// RSA/RC4/Salted-MAC licensing handshakes (<c>LICENSE_REQUEST 0x01</c> → <c>CLIENT_NEW_LICENSE_REQUEST 0x13</c> →
/// <c>PLATFORM_CHALLENGE 0x02</c> → <c>CLIENT_PLATFORM_CHALLENGE_RESPONSE 0x15</c> →
/// <c>NEW_LICENSE 0x03</c> / <c>UPGRADE_LICENSE 0x04</c> / <c>ERROR_ALERT 0xFF</c>) required by Linux <c>xrdp</c>
/// and Windows Server Remote Desktop Session Host (RDSH).
/// </summary>
internal sealed class RdpClientLicensing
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
    /// <c>LICENSE_PREAMBLE</c> (<c>MS-RDPELE §2.2.1.1</c>).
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

    private bool HandleLicenseRequest(ReadOnlySpan<byte> s, out byte[]? responsePdu)
    {
        responsePdu = null;
        if (_phase is not (Phase.Initial or Phase.Completed))
            return false;

        // 1. ServerRandom (32 bytes)
        if (s.Length < 32)
            return false;
        s[..32].CopyTo(_serverRandom);
        s = s[32..];

        // 2. ProductInfo: dwVersion(4), cbCompanyName(4), pbCompanyName, cbProductId(4), pbProductId
        if (s.Length < 8)
            return false;
        _ = BinaryPrimitives.ReadUInt32LittleEndian(s[0..4]); // dwVersion
        uint cbCompanyName = BinaryPrimitives.ReadUInt32LittleEndian(s[4..8]);
        s = s[8..];
        if (cbCompanyName < 2 || (cbCompanyName & 1u) != 0 || cbCompanyName > ushort.MaxValue || s.Length < (int)cbCompanyName + 4)
            return false;
        s = s[(int)cbCompanyName..];

        uint cbProductId = BinaryPrimitives.ReadUInt32LittleEndian(s[0..4]);
        s = s[4..];
        if (cbProductId < 2 || (cbProductId & 1u) != 0 || cbProductId > ushort.MaxValue || s.Length < (int)cbProductId)
            return false;
        s = s[(int)cbProductId..];

        // 3. KeyExchangeList (BB_KEY_EXCHG_ALG_BLOB = 0x000D)
        if (!TryReadBinaryBlob(ref s, out ushort keyExchType, out ReadOnlySpan<byte> keyExchData))
            return false;
        if ((keyExchType != BbKeyExchgAlgBlob && keyExchType != BbAnyBlob) || keyExchData.Length < 4 || (keyExchData.Length & 3) != 0)
            return false;

        bool supportsRsa = false;
        for (int off = 0; off + 4 <= keyExchData.Length; off += 4)
        {
            if (BinaryPrimitives.ReadUInt32LittleEndian(keyExchData.Slice(off, 4)) == KeyExchangeAlgRsa)
            {
                supportsRsa = true;
                break;
            }
        }
        if (!supportsRsa)
            return false;

        // 4. ServerCertificate (BB_CERTIFICATE_BLOB = 0x0003; may be length 0 when SC_SECURITY provided the cert)
        if (!TryReadBinaryBlob(ref s, out ushort certBlobType, out ReadOnlySpan<byte> certBlobData))
            return false;
        if (!certBlobData.IsEmpty && certBlobType != BbCertificateBlob && certBlobType != BbAnyBlob)
            return false;

        ReadOnlySpan<byte> effectiveCert = certBlobData.IsEmpty ? _fallbackServerCertBlob : certBlobData;
        if (!StandardRdpSecurity.TryExtractServerRsaPublicKey(effectiveCert, out BigInteger modulus, out BigInteger exponent, out int modulusBytes))
            return false;

        // 5. ScopeList: dwScopeCount(4) + ScopeArray[dwScopeCount]
        if (s.Length < 4)
            return false;
        uint scopeCount = BinaryPrimitives.ReadUInt32LittleEndian(s[0..4]);
        s = s[4..];
        if (scopeCount > 256 || s.Length < (long)scopeCount * 4L)
            return false;
        for (uint i = 0; i < scopeCount; i++)
        {
            if (!TryReadBinaryBlob(ref s, out ushort scopeType, out ReadOnlySpan<byte> scopeData))
                return false;
            if (!scopeData.IsEmpty && scopeType != BbScopeBlob && scopeType != BbAnyBlob)
                return false;
        }

        // 6. Generate randoms, derive [MS-RDPELE] keys + HWID, and RSA-encrypt 48-byte PreMasterSecret
        if (_clientRandomOverride is not null)
            _clientRandomOverride.CopyTo(_clientRandom, 0);
        else
            RandomNumberGenerator.Fill(_clientRandom);

        if (_preMasterOverride is not null)
            _preMasterOverride.CopyTo(_preMasterSecret, 0);
        else
            RandomNumberGenerator.Fill(_preMasterSecret);

        DeriveLicensingKeysAndHwid(_preMasterSecret, _clientRandom, _serverRandom, _clientMachineName, _macSaltKey, _licensingEncryptionKey, _hardwareId);

        BigInteger preMasterInt = new(_preMasterSecret, isUnsigned: true, isBigEndian: false);
        if (preMasterInt >= modulus || modulus.Sign <= 0 || exponent.Sign <= 0 || modulusBytes + 8 > ushort.MaxValue)
            return false;

        BigInteger encPreMasterInt = BigInteger.ModPow(preMasterInt, exponent, modulus);
        ushort encBlobLen = (ushort)(modulusBytes + 8);
        byte[] encPreMasterPadded = new byte[encBlobLen];
        if (!encPreMasterInt.TryWriteBytes(encPreMasterPadded.AsSpan(0, modulusBytes), out _, isUnsigned: true, isBigEndian: false))
            return false;

        // 7. Build CLIENT_NEW_LICENSE_REQUEST (0x13)
        byte[] userBytes = BuildNullTerminatedAscii(_clientUserName);
        byte[] machineBytes = BuildNullTerminatedAscii(_clientMachineName);

        int totalLen = 4 + 4 + 4 + 32 + (4 + encPreMasterPadded.Length) + (4 + userBytes.Length) + (4 + machineBytes.Length);
        if (totalLen > ushort.MaxValue)
            return false;

        byte[] pdu = new byte[totalLen];
        Span<byte> dst = pdu;
        WritePreamble(dst, MsgNewLicenseRequest, (ushort)totalLen);

        int pos = 4;
        BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(pos, 4), KeyExchangeAlgRsa);
        pos += 4;
        BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(pos, 4), PlatformIdWinNtPost52Microsoft);
        pos += 4;
        _clientRandom.CopyTo(dst.Slice(pos, 32));
        pos += 32;

        pos += WriteBinaryBlob(dst[pos..], BbRandomBlob, encPreMasterPadded);
        pos += WriteBinaryBlob(dst[pos..], BbClientUserNameBlob, userBytes);
        _ = WriteBinaryBlob(dst[pos..], BbClientMachineNameBlob, machineBytes);

        _lastSentPdu = pdu;
        _phase = Phase.NewRequestSent;
        responsePdu = pdu;
        return true;
    }

    private bool HandlePlatformChallenge(ReadOnlySpan<byte> s, out byte[]? responsePdu)
    {
        responsePdu = null;
        if (_phase != Phase.NewRequestSent || s.Length < 4 + 4 + 16)
            return false;

        // Skip 4-byte ConnectFlags/Reserved
        s = s[4..];
        if (!TryReadBinaryBlob(ref s, out _, out ReadOnlySpan<byte> encryptedChallenge) || s.Length < 16)
            return false;

        ReadOnlySpan<byte> packetMac = s[..16];
        byte[] clearChallenge = TransformRc4WithLicenseKey(_licensingEncryptionKey, encryptedChallenge);

        Span<byte> expectedMac = stackalloc byte[16];
        ComputeLicenseMac(_macSaltKey, clearChallenge, expectedMac);
        if (!CryptographicOperations.FixedTimeEquals(packetMac, expectedMac))
            return false;

        // Build PLATFORM_CHALLENGE_RESPONSE_DATA (8 + cbChallenge)
        int respDataLen = 8 + clearChallenge.Length;
        if (respDataLen > ushort.MaxValue)
            return false;

        byte[] challengeRespClear = new byte[respDataLen];
        BinaryPrimitives.WriteUInt16LittleEndian(challengeRespClear.AsSpan(0, 2), PlatformChallengeResponseVersion);
        BinaryPrimitives.WriteUInt16LittleEndian(challengeRespClear.AsSpan(2, 2), OtherPlatformChallengeType);
        BinaryPrimitives.WriteUInt16LittleEndian(challengeRespClear.AsSpan(4, 2), LicenseDetailDetail);
        BinaryPrimitives.WriteUInt16LittleEndian(challengeRespClear.AsSpan(6, 2), (ushort)clearChallenge.Length);
        clearChallenge.CopyTo(challengeRespClear.AsSpan(8));

        // MAC over (PLATFORM_CHALLENGE_RESPONSE_DATA || HWID)
        byte[] macInput = new byte[challengeRespClear.Length + _hardwareId.Length];
        challengeRespClear.CopyTo(macInput.AsSpan(0));
        _hardwareId.CopyTo(macInput.AsSpan(challengeRespClear.Length));

        Span<byte> responseMac = stackalloc byte[16];
        ComputeLicenseMac(_macSaltKey, macInput, responseMac);

        byte[] encChallengeResp = TransformRc4WithLicenseKey(_licensingEncryptionKey, challengeRespClear);
        byte[] encHwid = TransformRc4WithLicenseKey(_licensingEncryptionKey, _hardwareId);

        int totalLen = 4 + (4 + encChallengeResp.Length) + (4 + encHwid.Length) + 16;
        if (totalLen > ushort.MaxValue)
            return false;

        byte[] pdu = new byte[totalLen];
        Span<byte> dst = pdu;
        WritePreamble(dst, MsgPlatformChallengeResponse, (ushort)totalLen);

        int pos = 4;
        pos += WriteBinaryBlob(dst[pos..], BbEncryptedDataBlob, encChallengeResp);
        pos += WriteBinaryBlob(dst[pos..], BbEncryptedDataBlob, encHwid);
        responseMac.CopyTo(dst.Slice(pos, 16));

        _lastSentPdu = pdu;
        _phase = Phase.ChallengeResponseSent;
        responsePdu = pdu;
        return true;
    }

    private bool HandleNewOrUpgradeLicense(ReadOnlySpan<byte> s, out bool isCompleted)
    {
        isCompleted = false;
        if (_phase is not (Phase.NewRequestSent or Phase.ChallengeResponseSent) || s.Length < 4 + 16)
            return false;

        if (!TryReadBinaryBlob(ref s, out _, out ReadOnlySpan<byte> encryptedCal) || s.Length < 16)
            return false;

        ReadOnlySpan<byte> packetMac = s[..16];
        byte[] clearCal = TransformRc4WithLicenseKey(_licensingEncryptionKey, encryptedCal);

        Span<byte> expectedMac = stackalloc byte[16];
        ComputeLicenseMac(_macSaltKey, clearCal, expectedMac);
        if (!CryptographicOperations.FixedTimeEquals(packetMac, expectedMac))
            return false;

        // Validate inner NEW_LICENSE_INFO structure: dwVersion(4), cbScope(4)+Scope, cbCompanyName(4)+CompanyName, cbProductId(4)+ProductId, cbLicenseInfo(4)+LicenseInfo
        ReadOnlySpan<byte> cal = clearCal;
        if (cal.Length < 8)
            return false;
        cal = cal[4..]; // dwVersion (os_minor + os_major)

        for (int field = 0; field < 4; field++)
        {
            if (cal.Length < 4)
                return false;
            uint cbField = BinaryPrimitives.ReadUInt32LittleEndian(cal[0..4]);
            cal = cal[4..];
            if (cbField > (uint)cal.Length)
                return false;
            cal = cal[(int)cbField..];
        }

        _phase = Phase.Completed;
        isCompleted = true;
        return true;
    }

    private bool HandleErrorAlert(ReadOnlySpan<byte> s, out byte[]? responsePdu, out bool isCompleted)
    {
        responsePdu = null;
        isCompleted = false;

        if (s.Length < 8 + 4)
            return false;

        uint dwErrorCode = BinaryPrimitives.ReadUInt32LittleEndian(s[0..4]);
        uint dwStateTransition = BinaryPrimitives.ReadUInt32LittleEndian(s[4..8]);
        ReadOnlySpan<byte> rest = s[8..];
        if (!TryReadBinaryBlob(ref rest, out _, out _))
            return false;

        if (dwErrorCode == StatusValidClient || dwStateTransition == StNoTransition)
        {
            _phase = Phase.Completed;
            isCompleted = true;
            return true;
        }

        switch (dwStateTransition)
        {
            case StResetPhaseToStart:
                _phase = Phase.Initial;
                _lastSentPdu = null;
                return true;

            case StResendLastMessage:
                responsePdu = _lastSentPdu;
                return true;

            case StTotalAbort:
            default:
                _phase = Phase.Aborted;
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
        // [MS-RDPELE §5.1.1]:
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

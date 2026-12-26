using System.Buffers.Binary;
using System.Numerics;
using System.Security.Cryptography;
using HvRDP.Security;

namespace HvRDP.Protocol;

internal sealed partial class RdpClientLicensing
{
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

        // 6. Generate randoms, derive keys + HWID, and RSA-encrypt 48-byte PreMasterSecret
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
}

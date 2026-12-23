using System.Buffers.Binary;
using System.Numerics;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using HvRDP.Protocol;

namespace HvRDP.Security;

/// <summary>
/// Pure C# Standard RDP Security layer (<c>MS-RDPBCGR §5.3</c>) for guests selecting <c>PROTOCOL_RDP</c>
/// on the inner X.224 hop (e.g. Linux <c>xrdp</c> over Hyper-V <c>hv_sock</c> with <c>security_layer=rdp</c>).
/// Implements textbook unsigned little-endian RSA <c>ClientRandom</c> exchange (<c>CERT_CHAIN_VERSION_1</c> &amp; <c>2</c>),
/// 40/56/128-bit RC4 key derivation, Salted &amp; Standard MAC signatures, and 4096-packet key rotation.
/// </summary>
internal sealed class StandardRdpSecurity : IRdpSecurityLayer
{
    public const uint EncryptionMethodNone = 0x00000000u;
    public const uint EncryptionMethod40Bit = 0x00000001u;
    public const uint EncryptionMethod128Bit = 0x00000002u;
    public const uint EncryptionMethod56Bit = 0x00000008u;
    public const uint EncryptionMethodFips = 0x00000010u;

    public const uint EncryptionLevelNone = 0u;
    public const uint EncryptionLevelLow = 1u;
    public const uint EncryptionLevelClientCompatible = 2u;
    public const uint EncryptionLevelHigh = 3u;
    public const uint EncryptionLevelFips = 4u;

    public const ushort SecExchangePkt = 0x0001;
    public const ushort SecLicenseEncryptSc = 0x0200;

    private const uint CertChainVersionMask = 0x7FFFFFFFu;
    private const uint CertChainVersion1 = 0x00000001u;
    private const uint CertChainVersion2 = 0x00000002u;
    private const uint SignatureAlgRsa = 0x00000001u;
    private const uint KeyExchangeAlgRsa = 0x00000001u;
    private const ushort BbRsaKeyBlob = 0x0006;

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

    private static ReadOnlySpan<byte> Salt40Or56 => [0xD1, 0x26, 0x9E];

    private sealed class Rc4Cipher
    {
        private readonly byte[] _s = new byte[256];
        private int _i;
        private int _j;

        public void Initialize(ReadOnlySpan<byte> key)
        {
            for (int k = 0; k < 256; k++)
                _s[k] = (byte)k;

            int j = 0;
            for (int i = 0; i < 256; i++)
            {
                j = (j + _s[i] + key[i % key.Length]) & 0xFF;
                (_s[i], _s[j]) = (_s[j], _s[i]);
            }

            _i = 0;
            _j = 0;
        }

        public void Transform(Span<byte> buffer)
        {
            int i = _i;
            int j = _j;
            byte[] s = _s;

            for (int idx = 0; idx < buffer.Length; idx++)
            {
                i = (i + 1) & 0xFF;
                byte si = s[i];
                j = (j + si) & 0xFF;
                byte sj = s[j];
                s[i] = sj;
                s[j] = si;
                buffer[idx] ^= s[(si + sj) & 0xFF];
            }

            _i = i;
            _j = j;
        }
    }

    private readonly object _encryptGate = new();
    private readonly object _decryptGate = new();
    private readonly uint _encryptionMethod;
    private readonly uint _encryptionLevel;
    private readonly int _rc4KeyLength;
    private readonly bool _useSaltedChecksum;

    private readonly byte[] _macKey = new byte[16];
    private readonly byte[] _encryptKey = new byte[16];
    private readonly byte[] _encryptUpdateKey = new byte[16];
    private readonly byte[] _decryptKey = new byte[16];
    private readonly byte[] _decryptUpdateKey = new byte[16];
    private readonly Rc4Cipher _encryptCipher = new();
    private readonly Rc4Cipher _decryptCipher = new();

    private uint _encryptUseCount;
    private uint _encryptChecksumUseCount;
    private uint _decryptUseCount;
    private uint _decryptChecksumUseCount;

    internal StandardRdpSecurity(
        uint encryptionMethod,
        uint encryptionLevel,
        ReadOnlySpan<byte> clientRandom,
        ReadOnlySpan<byte> serverRandom,
        bool isServerSide = false,
        bool useSaltedChecksum = true)
    {
        if (clientRandom.Length != 32 || serverRandom.Length != 32)
            throw new HvRdpProtocolException(HvRdpErrorCode.SecurityLayerFailed, "Standard RDP Security requires 32-byte ClientRandom and ServerRandom.");

        if (encryptionMethod is not (EncryptionMethod40Bit or EncryptionMethod56Bit or EncryptionMethod128Bit))
            throw new HvRdpProtocolException(HvRdpErrorCode.SecurityLayerFailed, $"Unsupported Standard RDP EncryptionMethod 0x{encryptionMethod:X8}.");

        if (encryptionLevel is EncryptionLevelNone or > EncryptionLevelHigh)
            throw new HvRdpProtocolException(HvRdpErrorCode.SecurityLayerFailed, $"Unsupported Standard RDP EncryptionLevel {encryptionLevel}.");

        _encryptionMethod = encryptionMethod;
        _encryptionLevel = encryptionLevel;
        _useSaltedChecksum = useSaltedChecksum;
        _rc4KeyLength = encryptionMethod == EncryptionMethod128Bit ? 16 : 8;

        EstablishKeys(clientRandom, serverRandom, isServerSide);
    }

    public bool IsEncrypted => _encryptionMethod != 0 && _encryptionLevel != 0;

    public bool UseSaltedChecksum => IsEncrypted && _useSaltedChecksum;

    public uint EncryptionMethod => _encryptionMethod;

    public uint EncryptionLevel => _encryptionLevel;

    /// <summary>
    /// Parses the server RSA public key from <c>SC_SECURITY</c>, encrypts a fresh 32-byte <c>ClientRandom</c>,
    /// builds the <c>Security Exchange PDU</c> MCS payload, and derives the RC4/MAC session keys.
    /// </summary>
    public static StandardRdpSecurity CreateClientHandshake(
        uint encryptionMethod,
        uint encryptionLevel,
        ReadOnlySpan<byte> serverRandom,
        ReadOnlySpan<byte> serverCertificateBlob,
        out byte[] securityExchangeMcsPayload,
        ReadOnlySpan<byte> clientRandomOverride = default)
    {
        if (serverRandom.Length != 32)
        {
            throw new HvRdpProtocolException(
                HvRdpErrorCode.SecurityLayerFailed,
                $"Guest SC_SECURITY provided invalid ServerRandom length ({serverRandom.Length}, expected 32).");
        }

        if (!TryExtractServerRsaPublicKey(serverCertificateBlob, out BigInteger modulus, out BigInteger exponent, out int modulusBytes))
        {
            throw new HvRdpProtocolException(
                HvRdpErrorCode.SecurityLayerFailed,
                "Failed to extract valid RSA public key from guest SC_SECURITY ServerCertificate.");
        }

        Span<byte> clientRandom = stackalloc byte[32];
        if (!clientRandomOverride.IsEmpty)
        {
            if (clientRandomOverride.Length != 32)
                throw new ArgumentException("clientRandomOverride must be 32 bytes.", nameof(clientRandomOverride));
            clientRandomOverride.CopyTo(clientRandom);
        }
        else
        {
            RandomNumberGenerator.Fill(clientRandom);
        }

        // [MS-RDPBCGR §5.3.4]: Unsigned little-endian textbook RSA (y = x^e mod n) + 8-byte zero padding.
        BigInteger x = new(clientRandom, isUnsigned: true, isBigEndian: false);
        if (x >= modulus || modulus.Sign <= 0 || exponent.Sign <= 0)
        {
            throw new HvRdpProtocolException(
                HvRdpErrorCode.SecurityLayerFailed,
                "Invalid RSA modulus/exponent parameters in guest SC_SECURITY certificate.");
        }

        BigInteger y = BigInteger.ModPow(x, exponent, modulus);
        uint encryptedFieldLen = checked((uint)(modulusBytes + 8));
        securityExchangeMcsPayload = new byte[4 + 4 + encryptedFieldLen];

        Span<byte> pdu = securityExchangeMcsPayload;
        BinaryPrimitives.WriteUInt16LittleEndian(pdu[0..2], (ushort)(SecExchangePkt | SecLicenseEncryptSc));
        BinaryPrimitives.WriteUInt16LittleEndian(pdu[2..4], 0);
        BinaryPrimitives.WriteUInt32LittleEndian(pdu[4..8], encryptedFieldLen);

        if (!y.TryWriteBytes(pdu.Slice(8, modulusBytes), out _, isUnsigned: true, isBigEndian: false))
        {
            throw new HvRdpProtocolException(
                HvRdpErrorCode.SecurityLayerFailed,
                "RSA modular exponentiation result exceeded server modulus byte length.");
        }

        return new StandardRdpSecurity(encryptionMethod, encryptionLevel, clientRandom, serverRandom, isServerSide: false);
    }

    public static bool TryExtractServerRsaPublicKey(
        ReadOnlySpan<byte> certBlob,
        out BigInteger modulus,
        out BigInteger exponent,
        out int modulusByteLength)
    {
        modulus = default;
        exponent = default;
        modulusByteLength = 0;

        if (certBlob.Length < 12)
            return false;

        uint dwVersion = BinaryPrimitives.ReadUInt32LittleEndian(certBlob[0..4]);
        ReadOnlySpan<byte> body = certBlob[4..];

        switch (dwVersion & CertChainVersionMask)
        {
            case CertChainVersion1:
            {
                // PROPRIETARYSERVERCERTIFICATE ([MS-RDPBCGR §2.2.1.4.3.1.1])
                if (body.Length < 12)
                    return false;

                uint sigAlg = BinaryPrimitives.ReadUInt32LittleEndian(body[0..4]);
                uint keyAlg = BinaryPrimitives.ReadUInt32LittleEndian(body[4..8]);
                ushort keyBlobType = BinaryPrimitives.ReadUInt16LittleEndian(body[8..10]);
                ushort keyBlobLen = BinaryPrimitives.ReadUInt16LittleEndian(body[10..12]);
                if (sigAlg != SignatureAlgRsa || keyAlg != KeyExchangeAlgRsa || keyBlobType != BbRsaKeyBlob)
                    return false;

                body = body[12..];
                if (keyBlobLen < 28 || body.Length < keyBlobLen)
                    return false;

                ReadOnlySpan<byte> rsaBlob = body[..keyBlobLen];
                if (!rsaBlob[..4].SequenceEqual("RSA1"u8))
                    return false;

                uint keyLen = BinaryPrimitives.ReadUInt32LittleEndian(rsaBlob[4..8]);
                uint bitLen = BinaryPrimitives.ReadUInt32LittleEndian(rsaBlob[8..12]);
                uint dataLen = BinaryPrimitives.ReadUInt32LittleEndian(rsaBlob[12..16]);
                ReadOnlySpan<byte> pubExpLe = rsaBlob[16..20];

                if (keyLen <= 8 || keyLen > 2056 || 20UL + keyLen > (ulong)rsaBlob.Length)
                    return false;
                if (bitLen < 512 || bitLen > 16384 || keyLen != (bitLen / 8u) + 8u || dataLen != (bitLen / 8u) - 1u)
                    return false;

                int modLen = (int)(keyLen - 8u);
                ReadOnlySpan<byte> modLe = rsaBlob.Slice(20, modLen);

                modulus = new BigInteger(modLe, isUnsigned: true, isBigEndian: false);
                exponent = new BigInteger(pubExpLe, isUnsigned: true, isBigEndian: false);
                modulusByteLength = modLen;
                return modulus.Sign > 0 && exponent.Sign > 0 && !modulus.IsEven;
            }

            case CertChainVersion2:
            {
                // X509_CERTIFICATE_CHAIN ([MS-RDPELE §2.2.1.4.2])
                if (body.Length < 4)
                    return false;

                uint count = BinaryPrimitives.ReadUInt32LittleEndian(body[0..4]);
                if (count == 0 || count > 32)
                    return false;

                body = body[4..];
                ReadOnlySpan<byte> leafDer = default;
                for (uint i = 0; i < count; i++)
                {
                    if (body.Length < 4)
                        return false;
                    uint cbCert = BinaryPrimitives.ReadUInt32LittleEndian(body[0..4]);
                    body = body[4..];
                    if (cbCert == 0 || cbCert > (uint)body.Length)
                        return false;
                    leafDer = body[..(int)cbCert];
                    body = body[(int)cbCert..];
                }

                try
                {
                    using X509Certificate2 x509 = X509CertificateLoader.LoadCertificate(leafDer);
                    using RSA? rsa = x509.GetRSAPublicKey();
                    if (rsa is null)
                        return false;

                    RSAParameters p = rsa.ExportParameters(includePrivateParameters: false);
                    if (p.Modulus is not { Length: >= 64 and <= 2048 } || p.Exponent is not { Length: >= 1 and <= 16 })
                        return false;

                    modulus = new BigInteger(p.Modulus, isUnsigned: true, isBigEndian: true);
                    exponent = new BigInteger(p.Exponent, isUnsigned: true, isBigEndian: true);
                    modulusByteLength = p.Modulus.Length;
                    return modulus.Sign > 0 && exponent.Sign > 0 && !modulus.IsEven;
                }
                catch
                {
                    return false;
                }
            }

            default:
                return false;
        }
    }

    public byte[] WrapSlowPathPayload(ushort secFlags, ReadOnlySpan<byte> clearPayload)
    {
        ushort flags = (ushort)(secFlags | RdpActivationAndPdu.SecEncrypt | (_useSaltedChecksum ? RdpActivationAndPdu.SecSecureChecksum : 0));
        byte[] packet = new byte[12 + clearPayload.Length];
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(0, 2), flags);
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(2, 2), 0);
        clearPayload.CopyTo(packet.AsSpan(12));

        lock (_encryptGate)
        {
            if (_useSaltedChecksum)
                ComputeSaltedMacSignature(clearPayload, _encryptChecksumUseCount, packet.AsSpan(4, 8));
            else
                ComputeMacSignature(clearPayload, packet.AsSpan(4, 8));

            EncryptInPlaceLocked(packet.AsSpan(12));
        }

        return packet;
    }

    public bool TryUnwrapSlowPathPayload(ref ReadOnlySpan<byte> payload, bool expectSecurityHeader, out ushort secFlags)
    {
        secFlags = 0;

        // Under ENCRYPTION_LEVEL_LOW (1), server -> client traffic carries no security header after licensing completes.
        if (_encryptionLevel < EncryptionLevelClientCompatible && !expectSecurityHeader)
            return true;

        if (payload.Length < 4)
            return false;

        secFlags = BinaryPrimitives.ReadUInt16LittleEndian(payload[0..2]);
        if ((secFlags & RdpActivationAndPdu.SecEncrypt) == 0)
        {
            // Unencrypted licensing or message-channel control packet (e.g. ERROR_ALERT / SEC_HEARTBEAT)
            // is permitted when an explicit security header is expected.
            ushort allowedUnencryptedFlags = (ushort)(
                RdpActivationAndPdu.SecLicensePkt |
                RdpActivationAndPdu.SecLicenseEncryptCs |
                (expectSecurityHeader
                    ? (RdpActivationAndPdu.SecHeartbeat | RdpActivationAndPdu.SecAutodetectReq | RdpActivationAndPdu.SecAutodetectRsp)
                    : 0));
            if (_encryptionLevel >= EncryptionLevelClientCompatible &&
                (secFlags & allowedUnencryptedFlags) == 0)
            {
                return false;
            }

            payload = payload[4..];
            return true;
        }

        if (payload.Length < 12)
            return false;

        ReadOnlySpan<byte> receivedMac = payload.Slice(4, 8);
        byte[] clearCopy = payload[12..].ToArray();
        Span<byte> expectedMac = stackalloc byte[8];

        lock (_decryptGate)
        {
            uint checksumCount = _decryptChecksumUseCount;
            DecryptInPlaceLocked(clearCopy);

            if ((secFlags & RdpActivationAndPdu.SecSecureChecksum) != 0)
                ComputeSaltedMacSignature(clearCopy, checksumCount, expectedMac);
            else
                ComputeMacSignature(clearCopy, expectedMac);
        }

        if (!CryptographicOperations.FixedTimeEquals(receivedMac, expectedMac))
            return false;

        payload = clearCopy;
        return true;
    }

    public byte[] WrapFastPathInput(byte numEvents, ReadOnlySpan<byte> clearEvents)
    {
        byte fpFlags = (byte)(0x02 | (_useSaltedChecksum ? 0x01 : 0));
        int extraNumEventsByte = numEvents > 15 ? 1 : 0;
        byte headerEventsField = numEvents <= 15 ? numEvents : (byte)0;

        int bodyAfterLen = 8 + extraNumEventsByte + clearEvents.Length;
        int hdrLen = (2 + bodyAfterLen <= 0x7F) ? 2 : 3;
        int totalLen = hdrLen + bodyAfterLen;

        byte[] pdu = new byte[totalLen];
        pdu[0] = (byte)((fpFlags << 6) | (headerEventsField << 2));
        if (hdrLen == 2)
        {
            pdu[1] = (byte)totalLen;
        }
        else
        {
            BinaryPrimitives.WriteUInt16BigEndian(pdu.AsSpan(1, 2), (ushort)(0x8000 | totalLen));
        }

        if (extraNumEventsByte != 0)
            pdu[hdrLen + 8] = numEvents;

        int cipherOffset = hdrLen + 8 + extraNumEventsByte;
        clearEvents.CopyTo(pdu.AsSpan(cipherOffset));

        lock (_encryptGate)
        {
            if (_useSaltedChecksum)
                ComputeSaltedMacSignature(clearEvents, _encryptChecksumUseCount, pdu.AsSpan(hdrLen, 8));
            else
                ComputeMacSignature(clearEvents, pdu.AsSpan(hdrLen, 8));

            EncryptInPlaceLocked(pdu.AsSpan(cipherOffset));
        }

        return pdu;
    }

    public bool TryUnwrapFastPathOutput(byte encryptionFlags, ref ReadOnlySpan<byte> payload)
    {
        if ((encryptionFlags & 0x02) == 0)
            return true;

        if (payload.Length < 8)
            return false;

        ReadOnlySpan<byte> receivedMac = payload[..8];
        byte[] clearCopy = payload[8..].ToArray();
        Span<byte> expectedMac = stackalloc byte[8];

        lock (_decryptGate)
        {
            uint checksumCount = _decryptChecksumUseCount;
            DecryptInPlaceLocked(clearCopy);

            if ((encryptionFlags & 0x01) != 0)
                ComputeSaltedMacSignature(clearCopy, checksumCount, expectedMac);
            else
                ComputeMacSignature(clearCopy, expectedMac);
        }

        if (!CryptographicOperations.FixedTimeEquals(receivedMac, expectedMac))
            return false;

        payload = clearCopy;
        return true;
    }

    private void EstablishKeys(ReadOnlySpan<byte> clientRandom, ReadOnlySpan<byte> serverRandom, bool isServerSide)
    {
        Span<byte> preMaster = stackalloc byte[48];
        clientRandom[..24].CopyTo(preMaster[..24]);
        serverRandom[..24].CopyTo(preMaster[24..]);

        Span<byte> masterSecret = stackalloc byte[48];
        SaltedHash(preMaster, "A"u8, clientRandom, serverRandom, masterSecret[0..16]);
        SaltedHash(preMaster, "BB"u8, clientRandom, serverRandom, masterSecret[16..32]);
        SaltedHash(preMaster, "CCC"u8, clientRandom, serverRandom, masterSecret[32..48]);

        Span<byte> sessionKeyBlob = stackalloc byte[48];
        SaltedHash(masterSecret, "X"u8, clientRandom, serverRandom, sessionKeyBlob[0..16]);
        SaltedHash(masterSecret, "YY"u8, clientRandom, serverRandom, sessionKeyBlob[16..32]);
        SaltedHash(masterSecret, "ZZZ"u8, clientRandom, serverRandom, sessionKeyBlob[32..48]);

        sessionKeyBlob[0..16].CopyTo(_macKey);

        if (isServerSide)
        {
            Md5Concat(sessionKeyBlob[16..32], clientRandom, serverRandom, _encryptKey);
            Md5Concat(sessionKeyBlob[32..48], clientRandom, serverRandom, _decryptKey);
        }
        else
        {
            Md5Concat(sessionKeyBlob[16..32], clientRandom, serverRandom, _decryptKey);
            Md5Concat(sessionKeyBlob[32..48], clientRandom, serverRandom, _encryptKey);
        }

        ApplyKeyStrengthSalt(_macKey);
        ApplyKeyStrengthSalt(_encryptKey);
        ApplyKeyStrengthSalt(_decryptKey);

        _encryptKey.CopyTo(_encryptUpdateKey, 0);
        _decryptKey.CopyTo(_decryptUpdateKey, 0);

        _encryptCipher.Initialize(_encryptKey.AsSpan(0, _rc4KeyLength));
        _decryptCipher.Initialize(_decryptKey.AsSpan(0, _rc4KeyLength));
    }

    private void EncryptInPlaceLocked(Span<byte> data)
    {
        if (_encryptUseCount >= 4096)
        {
            RotateKey(_encryptKey, _encryptUpdateKey);
            _encryptCipher.Initialize(_encryptKey.AsSpan(0, _rc4KeyLength));
            _encryptUseCount = 0;
        }

        _encryptCipher.Transform(data);
        _encryptUseCount++;
        _encryptChecksumUseCount++;
    }

    private void DecryptInPlaceLocked(Span<byte> data)
    {
        if (_decryptUseCount >= 4096)
        {
            RotateKey(_decryptKey, _decryptUpdateKey);
            _decryptCipher.Initialize(_decryptKey.AsSpan(0, _rc4KeyLength));
            _decryptUseCount = 0;
        }

        _decryptCipher.Transform(data);
        _decryptUseCount++;
        _decryptChecksumUseCount++;
    }

    private void RotateKey(byte[] currentKey, ReadOnlySpan<byte> updateKey)
    {
        Span<byte> sha1Digest = stackalloc byte[20];
        using (var sha1 = IncrementalHash.CreateHash(HashAlgorithmName.SHA1))
        {
            sha1.AppendData(updateKey[.._rc4KeyLength]);
            sha1.AppendData(Pad1);
            sha1.AppendData(currentKey.AsSpan(0, _rc4KeyLength));
            _ = sha1.TryGetHashAndReset(sha1Digest, out _);
        }

        using (var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5))
        {
            md5.AppendData(updateKey[.._rc4KeyLength]);
            md5.AppendData(Pad2);
            md5.AppendData(sha1Digest);
            _ = md5.TryGetHashAndReset(currentKey, out _);
        }

        var tempRc4 = new Rc4Cipher();
        tempRc4.Initialize(currentKey.AsSpan(0, _rc4KeyLength));
        tempRc4.Transform(currentKey.AsSpan(0, _rc4KeyLength));

        ApplyKeyStrengthSalt(currentKey);
    }

    private void ApplyKeyStrengthSalt(Span<byte> key)
    {
        if (_encryptionMethod == EncryptionMethod40Bit)
            Salt40Or56[..3].CopyTo(key);
        else if (_encryptionMethod == EncryptionMethod56Bit)
            Salt40Or56[..1].CopyTo(key);
    }

    private void ComputeMacSignature(ReadOnlySpan<byte> data, Span<byte> outMac8)
    {
        Span<byte> lenLe = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(lenLe, (uint)data.Length);

        Span<byte> sha1Digest = stackalloc byte[20];
        using (var sha1 = IncrementalHash.CreateHash(HashAlgorithmName.SHA1))
        {
            sha1.AppendData(_macKey.AsSpan(0, _rc4KeyLength));
            sha1.AppendData(Pad1);
            sha1.AppendData(lenLe);
            sha1.AppendData(data);
            _ = sha1.TryGetHashAndReset(sha1Digest, out _);
        }

        Span<byte> md5Digest = stackalloc byte[16];
        using (var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5))
        {
            md5.AppendData(_macKey.AsSpan(0, _rc4KeyLength));
            md5.AppendData(Pad2);
            md5.AppendData(sha1Digest);
            _ = md5.TryGetHashAndReset(md5Digest, out _);
        }

        md5Digest[..8].CopyTo(outMac8);
    }

    private void ComputeSaltedMacSignature(ReadOnlySpan<byte> data, uint encryptionCount, Span<byte> outMac8)
    {
        Span<byte> lenLe = stackalloc byte[4];
        Span<byte> countLe = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(lenLe, (uint)data.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(countLe, encryptionCount);

        Span<byte> sha1Digest = stackalloc byte[20];
        using (var sha1 = IncrementalHash.CreateHash(HashAlgorithmName.SHA1))
        {
            sha1.AppendData(_macKey.AsSpan(0, _rc4KeyLength));
            sha1.AppendData(Pad1);
            sha1.AppendData(lenLe);
            sha1.AppendData(data);
            sha1.AppendData(countLe);
            _ = sha1.TryGetHashAndReset(sha1Digest, out _);
        }

        Span<byte> md5Digest = stackalloc byte[16];
        using (var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5))
        {
            md5.AppendData(_macKey.AsSpan(0, _rc4KeyLength));
            md5.AppendData(Pad2);
            md5.AppendData(sha1Digest);
            _ = md5.TryGetHashAndReset(md5Digest, out _);
        }

        md5Digest[..8].CopyTo(outMac8);
    }

    private static void SaltedHash(
        ReadOnlySpan<byte> salt48,
        ReadOnlySpan<byte> label,
        ReadOnlySpan<byte> random1,
        ReadOnlySpan<byte> random2,
        Span<byte> outMd5)
    {
        Span<byte> sha1Digest = stackalloc byte[20];
        using (var sha1 = IncrementalHash.CreateHash(HashAlgorithmName.SHA1))
        {
            sha1.AppendData(label);
            sha1.AppendData(salt48);
            sha1.AppendData(random1);
            sha1.AppendData(random2);
            _ = sha1.TryGetHashAndReset(sha1Digest, out _);
        }

        using (var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5))
        {
            md5.AppendData(salt48);
            md5.AppendData(sha1Digest);
            _ = md5.TryGetHashAndReset(outMd5, out _);
        }
    }

    private static void Md5Concat(
        ReadOnlySpan<byte> part0,
        ReadOnlySpan<byte> part1,
        ReadOnlySpan<byte> part2,
        Span<byte> outMd5)
    {
        using var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        md5.AppendData(part0);
        md5.AppendData(part1);
        md5.AppendData(part2);
        _ = md5.TryGetHashAndReset(outMd5, out _);
    }
}

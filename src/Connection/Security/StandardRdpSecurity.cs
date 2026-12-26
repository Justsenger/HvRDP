using System.Buffers.Binary;
using System.Security.Cryptography;
using HvRDP.Protocol;

namespace HvRDP.Security;

/// <summary>
/// Standard RDP Security layer for virtual machines selecting <c>PROTOCOL_RDP</c>
/// on the inner X.224 hop (e.g. Linux <c>xrdp</c> over Hyper-V <c>hv_sock</c> with <c>security_layer=rdp</c>).
/// Implements textbook unsigned little-endian RSA <c>ClientRandom</c> exchange (<c>CERT_CHAIN_VERSION_1</c> &amp; <c>2</c>),
/// 40/56/128-bit RC4 key derivation, Salted &amp; Standard MAC signatures, and 4096-packet key rotation.
/// </summary>
internal sealed partial class StandardRdpSecurity : IRdpSecurityLayer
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

using System.Buffers;
using System.Buffers.Binary;
using System.Text;
using Microsoft.Win32;

namespace HvRDP.Protocol;

internal readonly record struct StaticChannelDefinition(string Name, uint Options);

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

/// <summary>
/// Sans-I/O T.124 GCC Conference Create Request &amp; Response encoder/decoder (<c>MS-RDPBCGR §2.2.1.3 / §2.2.1.4</c>).
/// Populates <c>TS_UD_CS_CORE.clientDigProductId</c> from host <c>Terminal Server\InstanceID</c> so Hyper-V VMMS
/// offers Basic Session shared-memory FBR (<c>Microsoft::Windows::RDS::Frame_Buffer::Control::v08.01</c>).
/// </summary>
internal static class GccConference
{
    private const ushort CsCore = 0xC001;
    private const ushort CsSecurity = 0xC002;
    private const ushort CsNet = 0xC003;
    private const ushort CsCluster = 0xC004;
    private const ushort CsMcsMsgChannel = 0xC006;

    private const ushort ScCore = 0x0C01;
    private const ushort ScSecurity = 0x0C02;
    private const ushort ScNet = 0x0C03;
    private const ushort ScMcsMsgChannel = 0x0C04;

    public const uint ChannelOptionInitialized = 0x80000000u;
    public const uint ChannelOptionEncryptRdp = 0x40000000u;
    public const uint ChannelOptionCompressRdp = 0x00800000u;
    public const uint ChannelOptionShowProtocol = 0x00200000u;

    // ITU-T T.124 (02/98) PER-encoded OID: length=5, { 0*40+0, 20, 124, 0, 1 }
    private static ReadOnlySpan<byte> T124OidPer => [0x05, 0x00, 0x14, 0x7C, 0x00, 0x01];
    private static ReadOnlySpan<byte> H221ClientKey => "Duca"u8;
    private static ReadOnlySpan<byte> H221ServerKey => "McDn"u8;

    public static string ReadLocalTerminalServerInstanceId()
    {
        try
        {
            using RegistryKey? key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Terminal Server");
            if (key?.GetValue("InstanceID") is string id && !string.IsNullOrWhiteSpace(id))
                return id.Trim();
        }
        catch
        {
        }
        return "00000000-0000-0000-0000-000000000000";
    }

    public static uint MapDeviceScaleFactor(uint desktopScale)
    {
        _ = desktopScale;
        return 100u;
    }

    public static (uint PhysicalWidthMm, uint PhysicalHeightMm) EstimatePhysicalDimensionsMm(int widthPx, int heightPx, uint desktopScale)
    {
        // Standard 96 DPI @ 100% scale (~25.4 mm per 96 * scale/100 px), clamped to [10..10000] mm per MS-RDPEDISP.
        double dpi = 96.0 * (Math.Clamp(desktopScale, 100u, 500u) / 100.0);
        uint physW = (uint)Math.Clamp((int)Math.Round(widthPx * 25.4 / dpi), 10, 10000);
        uint physH = (uint)Math.Clamp((int)Math.Round(heightPx * 25.4 / dpi), 10, 10000);
        return (physW, physH);
    }

    public static byte[] BuildConferenceCreateRequest(
        int width,
        int height,
        uint desktopScale,
        uint selectedProtocol,
        bool enhancedMode,
        ReadOnlySpan<StaticChannelDefinition> staticChannels,
        string? clientDigProductIdOverride = null)
    {
        var blocks = new ArrayBufferWriter<byte>(512);
        string productId = clientDigProductIdOverride ?? ReadLocalTerminalServerInstanceId();

        WriteClientCoreBlock(blocks, width, height, desktopScale, selectedProtocol, enhancedMode, productId);
        WriteClientClusterBlock(blocks);
        WriteClientSecurityBlock(blocks, useStandardRdpSec: selectedProtocol == RdpNegotiationProtocols.ProtocolRdp);
        if (!staticChannels.IsEmpty)
            WriteClientNetworkBlock(blocks, staticChannels);
        if (enhancedMode)
            WriteClientMessageChannelBlock(blocks);

        ReadOnlySpan<byte> userData = blocks.WrittenSpan;
        var gcc = new ArrayBufferWriter<byte>(userData.Length + 32);

        // ConnectData::Key = object (0) + T.124 OID
        WriteByte(gcc, 0x00);
        WriteBytes(gcc, T124OidPer);

        // ConnectData::connectPDU length = 14 + PER length size of userData + userData.Length?
        // Wait: in FreeRDP gcc_write_conference_create_request:
        // connectPDU contains:
        //   choice(0x00) [1] + selection(0x08) [1] + numeric_string("1" => 0x00, 0x10) [2] + padding(0x00) [1]
        //   + num_sets(0x01) [1] + choice(0xC0) [1] + h221("Duca" => 0x00, 'D','u','c','a') [5]
        //   + per_length(userData.Length) [1 or 2] + userData [N].
        // Notice 1+1+2+1+1+1+5 = 12 bytes + (2 bytes when userData.Length > 127, which CS_CORE=234 always is -> 14 bytes)!
        int userDataPerLenBytes = userData.Length > 0x7F ? 2 : 1;
        int connectPduLen = 12 + userDataPerLenBytes + userData.Length;
        BerPerCodec.WritePerLength(gcc, connectPduLen);

        WriteByte(gcc, 0x00); // ConnectGCCPDU -> conferenceCreateRequest (0)
        WriteByte(gcc, 0x08); // ConferenceCreateRequest optional userData present
        WriteByte(gcc, 0x00); // NumericString length (1 - min 1 = 0)
        WriteByte(gcc, 0x10); // NumericString "1"
        WriteByte(gcc, 0x00); // 1-byte padding
        WriteByte(gcc, 0x01); // UserData SET OF count = 1
        WriteByte(gcc, 0xC0); // value present + h221NonStandard (1)
        WriteByte(gcc, 0x00); // OCTET STRING length (4 - min 4 = 0)
        WriteBytes(gcc, H221ClientKey);
        BerPerCodec.WritePerLength(gcc, userData.Length);
        WriteBytes(gcc, userData);

        return gcc.WrittenSpan.ToArray();
    }

    public static bool TryParseConferenceCreateResponse(ReadOnlySpan<byte> gccPayload, out ServerGccConferenceInfo info)
    {
        info = default;
        var s = gccPayload;

        if (s.Length < 8)
            return false;

        // ConnectData::Key choice + T.124 OID
        s = s[1..];
        if (!s.StartsWith(T124OidPer))
            return false;
        s = s[T124OidPer.Length..];

        // ConnectData::connectPDU length (ignored by client per MS-RDPBCGR, we parse inner fields)
        if (!BerPerCodec.TryReadPerLength(ref s, out _))
            return false;

        if (s.IsEmpty)
            return false;
        s = s[1..]; // ConnectGCCPDU choice (0x14)

        if (!BerPerCodec.TryReadPerInteger16(ref s, 1001, out _)) // nodeID
            return false;
        if (!BerPerCodec.TryReadPerInteger(ref s, out _)) // tag
            return false;

        if (s.Length < 8)
            return false;
        byte gccResult = s[0];
        if (gccResult != 0)
            return false;

        byte numSets = s[1];
        byte userChoice = s[2];
        byte keyLen = s[3];
        if (numSets < 1 || userChoice != 0xC0 || keyLen != 0)
            return false;
        s = s[4..];

        if (!s.StartsWith(H221ServerKey))
            return false;
        s = s[H221ServerKey.Length..];

        if (!BerPerCodec.TryReadPerLength(ref s, out ushort serverBlocksLen) || s.Length < serverBlocksLen)
            return false;

        ReadOnlySpan<byte> blocks = s[..serverBlocksLen];
        uint serverVersion = 0x00080004u;
        uint earlyCaps = 0;
        ushort ioChannelId = 1003;
        ushort messageChannelId = 0;
        ushort[] staticChannelIds = [];
        uint encMethod = 0;
        uint encLevel = 0;
        byte[] serverRandom = [];
        byte[] serverCertBlob = [];

        while (!blocks.IsEmpty)
        {
            if (blocks.Length < 4)
                return false;

            ushort blockType = BinaryPrimitives.ReadUInt16LittleEndian(blocks[0..2]);
            ushort blockLen = BinaryPrimitives.ReadUInt16LittleEndian(blocks[2..4]);
            if (blockLen < 4 || blockLen > blocks.Length)
                return false;

            ReadOnlySpan<byte> body = blocks.Slice(4, blockLen - 4);
            blocks = blocks[blockLen..];

            switch (blockType)
            {
                case ScCore:
                    if (body.Length < 4)
                        return false;
                    serverVersion = BinaryPrimitives.ReadUInt32LittleEndian(body[0..4]);
                    if (body.Length >= 12)
                        earlyCaps = BinaryPrimitives.ReadUInt32LittleEndian(body[8..12]);
                    break;

                case ScNet:
                    if (body.Length < 4)
                        return false;
                    ioChannelId = BinaryPrimitives.ReadUInt16LittleEndian(body[0..2]);
                    ushort chCount = BinaryPrimitives.ReadUInt16LittleEndian(body[2..4]);
                    if (body.Length < 4 + chCount * 2)
                        return false;
                    staticChannelIds = new ushort[chCount];
                    for (int i = 0; i < chCount; i++)
                        staticChannelIds[i] = BinaryPrimitives.ReadUInt16LittleEndian(body.Slice(4 + i * 2, 2));
                    break;

                case ScSecurity:
                    if (body.Length < 8)
                        return false;
                    encMethod = BinaryPrimitives.ReadUInt32LittleEndian(body[0..4]);
                    encLevel = BinaryPrimitives.ReadUInt32LittleEndian(body[4..8]);
                    if ((encMethod != 0 || encLevel != 0) && body.Length >= 16)
                    {
                        uint randLen = BinaryPrimitives.ReadUInt32LittleEndian(body[8..12]);
                        uint certLen = BinaryPrimitives.ReadUInt32LittleEndian(body[12..16]);
                        if (randLen > 1024 || certLen > 65536 || 16L + randLen + certLen > body.Length)
                            return false;
                        serverRandom = body.Slice(16, (int)randLen).ToArray();
                        serverCertBlob = body.Slice(16 + (int)randLen, (int)certLen).ToArray();
                    }
                    break;

                case ScMcsMsgChannel:
                    if (body.Length < 2)
                        return false;
                    messageChannelId = BinaryPrimitives.ReadUInt16LittleEndian(body[0..2]);
                    break;
            }
        }

        info = new ServerGccConferenceInfo(
            serverVersion,
            earlyCaps,
            ioChannelId,
            staticChannelIds,
            encMethod,
            encLevel,
            serverRandom,
            serverCertBlob,
            messageChannelId);
        return true;
    }

    private static void WriteClientCoreBlock(
        IBufferWriter<byte> writer,
        int width,
        int height,
        uint desktopScale,
        uint selectedProtocol,
        bool enhancedMode,
        string clientDigProductId)
    {
        Span<byte> block = writer.GetSpan(234);
        block[..234].Clear();

        int evenWidth = enhancedMode ? (width & ~1) : width;
        if (evenWidth < HvRdpLimits.MinDesktopDimension)
            evenWidth = HvRdpLimits.MinDesktopDimension;

        BinaryPrimitives.WriteUInt16LittleEndian(block[0..2], CsCore);
        BinaryPrimitives.WriteUInt16LittleEndian(block[2..4], 234);

        // RDP 10.x client version: 0x00080011 (RDP 10.11 / Windows 11 modern client)
        BinaryPrimitives.WriteUInt32LittleEndian(block[4..8], 0x00080011u);
        BinaryPrimitives.WriteUInt16LittleEndian(block[8..10], (ushort)evenWidth);
        BinaryPrimitives.WriteUInt16LittleEndian(block[10..12], (ushort)height);
        BinaryPrimitives.WriteUInt16LittleEndian(block[12..14], 0xCA01); // RNS_UD_COLOR_8BPP (superseded by highColorDepth)
        BinaryPrimitives.WriteUInt16LittleEndian(block[14..16], 0xAA03); // RNS_UD_SAS_DEL
        BinaryPrimitives.WriteUInt32LittleEndian(block[16..20], 0x00000409u); // en-US layout
        BinaryPrimitives.WriteUInt32LittleEndian(block[20..24], 26100u); // clientBuild

        // clientName (32 bytes UTF-16LE, max 15 chars + null)
        string hostName = Environment.MachineName;
        if (hostName.Length > 15)
            hostName = hostName[..15];
        Encoding.Unicode.GetBytes(hostName.AsSpan(), block.Slice(24, 32));

        BinaryPrimitives.WriteUInt32LittleEndian(block[56..60], 4u);  // keyboardType = IBM Enhanced (101/102-key)
        BinaryPrimitives.WriteUInt32LittleEndian(block[60..64], 0u);  // keyboardSubType
        BinaryPrimitives.WriteUInt32LittleEndian(block[64..68], 12u); // keyboardFunctionKey = 12
        // block[68..132] = imeFileName (64 zero bytes)

        BinaryPrimitives.WriteUInt16LittleEndian(block[132..134], 0xCA01); // postBeta2ColorDepth
        BinaryPrimitives.WriteUInt16LittleEndian(block[134..136], 1);      // clientProductID = 1
        BinaryPrimitives.WriteUInt32LittleEndian(block[136..140], 0u);     // serialNumber = 0
        BinaryPrimitives.WriteUInt16LittleEndian(block[140..142], 0x0018); // highColorDepth = HIGH_COLOR_24BPP
        // supportedColorDepths: RNS_UD_24BPP_SUPPORT (1) | RNS_UD_16BPP_SUPPORT (2) | RNS_UD_15BPP_SUPPORT (4) | RNS_UD_32BPP_SUPPORT (8)
        BinaryPrimitives.WriteUInt16LittleEndian(block[142..144], 0x000F);

        // MouseX and HWHEEL are negotiated in Confirm Active, independently of these earlyCapabilityFlags:
        // RNS_UD_CS_SUPPORT_ERRINFO_PDU (0x0001) |
        // RNS_UD_CS_WANT_32BPP_SESSION (0x0002) |
        // RNS_UD_CS_VALID_CONNECTION_TYPE (0x0020) |
        // RNS_UD_CS_SUPPORT_DYNVC_GFX_PROTOCOL (0x0100) |
        // (Enhanced only: RNS_UD_CS_RELATIVE_MOUSE_INPUT (0x0010) |
        //                 RNS_UD_CS_SUPPORT_MONITOR_LAYOUT_PDU (0x0040) |
        //                 RNS_UD_CS_SUPPORT_NETCHAR_AUTODETECT (0x0080) |
        //                 RNS_UD_CS_SUPPORT_HEARTBEAT_PDU (0x0400))
        ushort earlyFlags = 0x0001 | 0x0002 | 0x0020 | 0x0100;
        if (enhancedMode)
            earlyFlags |= 0x0010 | 0x0040 | 0x0080 | 0x0400;
        BinaryPrimitives.WriteUInt16LittleEndian(block[144..146], earlyFlags);

        // clientDigProductId (64 bytes = 32 WCHARs): host Terminal Server\InstanceID unlocks VMMS Basic FBR!
        int maxProdChars = Math.Min(clientDigProductId.Length, 32);
        Encoding.Unicode.GetBytes(clientDigProductId.AsSpan(0, maxProdChars), block.Slice(146, 64));

        block[210] = 0x06; // CONNECTION_TYPE_LAN (6)
        block[211] = 0x00; // pad1octet
        BinaryPrimitives.WriteUInt32LittleEndian(block[212..216], selectedProtocol);

        uint clampedScale = Math.Clamp(desktopScale, HvRdpLimits.MinDesktopScale, HvRdpLimits.MaxDesktopScale);
        var (physW, physH) = EstimatePhysicalDimensionsMm(evenWidth, height, clampedScale);
        BinaryPrimitives.WriteUInt32LittleEndian(block[216..220], physW);
        BinaryPrimitives.WriteUInt32LittleEndian(block[220..224], physH);
        BinaryPrimitives.WriteUInt16LittleEndian(block[224..226], 0); // ORIENTATION_LANDSCAPE
        BinaryPrimitives.WriteUInt32LittleEndian(block[226..230], clampedScale);
        BinaryPrimitives.WriteUInt32LittleEndian(block[230..234], MapDeviceScaleFactor(clampedScale));

        writer.Advance(234);
    }

    private static void WriteClientClusterBlock(IBufferWriter<byte> writer)
    {
        Span<byte> block = writer.GetSpan(12);
        BinaryPrimitives.WriteUInt16LittleEndian(block[0..2], CsCluster);
        BinaryPrimitives.WriteUInt16LittleEndian(block[2..4], 12);
        // REDIRECTION_SUPPORTED (0x00000001) | (ServerSessionRedirectionVersionMask = Version 4 << 2 = 0x0000000C) -> 0x0000000D
        BinaryPrimitives.WriteUInt32LittleEndian(block[4..8], 0x0000000Du);
        BinaryPrimitives.WriteUInt32LittleEndian(block[8..12], 0u);
        writer.Advance(12);
    }

    private static void WriteClientSecurityBlock(IBufferWriter<byte> writer, bool useStandardRdpSec)
    {
        Span<byte> block = writer.GetSpan(12);
        BinaryPrimitives.WriteUInt16LittleEndian(block[0..2], CsSecurity);
        BinaryPrimitives.WriteUInt16LittleEndian(block[2..4], 12);
        // 40BIT (0x01) | 128BIT (0x02) | 56BIT (0x08) = 0x0000000B
        uint methods = useStandardRdpSec ? 0x0000000Bu : 0u;
        BinaryPrimitives.WriteUInt32LittleEndian(block[4..8], methods);
        BinaryPrimitives.WriteUInt32LittleEndian(block[8..12], 0u);
        writer.Advance(12);
    }

    private static void WriteClientNetworkBlock(IBufferWriter<byte> writer, ReadOnlySpan<StaticChannelDefinition> channels)
    {
        int totalLen = checked(8 + channels.Length * 12);
        Span<byte> block = writer.GetSpan(totalLen);
        block[..totalLen].Clear();

        BinaryPrimitives.WriteUInt16LittleEndian(block[0..2], CsNet);
        BinaryPrimitives.WriteUInt16LittleEndian(block[2..4], (ushort)totalLen);
        BinaryPrimitives.WriteUInt32LittleEndian(block[4..8], (uint)channels.Length);

        for (int i = 0; i < channels.Length; i++)
        {
            Span<byte> entry = block.Slice(8 + i * 12, 12);
            string name = channels[i].Name;
            int asciiLen = Math.Min(name.Length, 7);
            Encoding.ASCII.GetBytes(name.AsSpan(0, asciiLen), entry[..8]);
            BinaryPrimitives.WriteUInt32LittleEndian(entry[8..12], channels[i].Options);
        }

        writer.Advance(totalLen);
    }

    private static void WriteClientMessageChannelBlock(IBufferWriter<byte> writer)
    {
        Span<byte> block = writer.GetSpan(8);
        BinaryPrimitives.WriteUInt16LittleEndian(block[0..2], CsMcsMsgChannel);
        BinaryPrimitives.WriteUInt16LittleEndian(block[2..4], 8);
        BinaryPrimitives.WriteUInt32LittleEndian(block[4..8], 0u); // flags = 0
        writer.Advance(8);
    }

    private static void WriteByte(IBufferWriter<byte> writer, byte value)
    {
        var s = writer.GetSpan(1);
        s[0] = value;
        writer.Advance(1);
    }

    private static void WriteBytes(IBufferWriter<byte> writer, ReadOnlySpan<byte> values)
    {
        var s = writer.GetSpan(values.Length);
        values.CopyTo(s);
        writer.Advance(values.Length);
    }
}

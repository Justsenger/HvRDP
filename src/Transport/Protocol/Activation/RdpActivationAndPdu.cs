using System.Buffers;
using System.Buffers.Binary;
using System.Text;

namespace HvRDP.Protocol;

/// <summary>
/// Sans-I/O RDP Licensing, Client Info, Capability Exchange (<c>Demand Active</c> / <c>Confirm Active</c>),
/// Connection Finalization (<c>Synchronize</c>, <c>Control</c>, <c>FontList</c>), and Slow-Path Share Data PDUs.
/// Advertises no legacy GDI drawing orders.
/// </summary>
internal static partial class RdpActivationAndPdu
{
    public const ushort SecEncrypt = SecurityHeader.SecEncrypt;
    public const ushort SecInfoPkt = SecurityHeader.SecInfoPkt;
    public const ushort SecLicensePkt = SecurityHeader.SecLicensePkt;
    public const ushort SecLicenseEncryptCs = SecurityHeader.SecLicenseEncryptCs;
    public const ushort SecSecureChecksum = SecurityHeader.SecSecureChecksum;
    public const ushort SecAutodetectReq = SecurityHeader.SecAutodetectReq;
    public const ushort SecAutodetectRsp = SecurityHeader.SecAutodetectRsp;
    public const ushort SecHeartbeat = SecurityHeader.SecHeartbeat;

    private const ushort PduTypeDemandActive = 0x0001;
    private const ushort PduTypeConfirmActive = 0x0003;
    private const ushort PduTypeDeactivateAll = 0x0006;
    private const ushort PduTypeData = 0x0007;
    private const ushort TsProtocolVersion = 0x0010;

    private const byte PduType2Update = 0x02;
    private const byte PduType2Control = 0x14;
    private const byte PduType2Synchronize = 0x1F;
    private const byte PduType2SaveSessionInfo = 0x26;
    private const byte PduType2FontList = 0x27;
    private const byte PduType2FontMap = 0x28;
    private const byte PduType2SetErrorInfo = 0x2F;
    public const byte PduType2AutodetectRequest = 0x32;
    public const byte PduType2AutodetectResponse = 0x33;

    private const ushort CapTypeGeneral = 0x0001;
    private const ushort CapTypeBitmap = 0x0002;
    private const ushort CapTypeOrder = 0x0003;
    private const ushort CapTypeBitmapCache = 0x0004;
    private const ushort CapTypeControl = 0x0005;
    private const ushort CapTypeActivation = 0x0007;
    private const ushort CapTypePointer = 0x0008;
    private const ushort CapTypeShare = 0x0009;
    private const ushort CapTypeColorCache = 0x000A;
    private const ushort CapTypeSound = 0x000C;
    private const ushort CapTypeInput = 0x000D;
    private const ushort CapTypeFont = 0x000E;
    private const ushort CapTypeBrush = 0x000F;
    private const ushort CapTypeGlyphCache = 0x0010;
    private const ushort CapTypeOffscreenCache = 0x0011;
    private const ushort CapTypeBitmapCacheV2 = 0x0013;
    private const ushort CapTypeVirtualChannel = 0x0014;
    private const ushort CapTypeMultiFragmentUpdate = 0x001A;
    private const ushort CapTypeLargePointer = 0x001B;
    private const ushort CapTypeSurfaceCommands = 0x001C;
    private const ushort CapTypeBitmapCodecs = 0x001D;
    private const ushort CapTypeFrameAcknowledge = 0x001E;

    // Codec GUIDs
    // CODEC_GUID_NSCODEC: CA8D1BB9-000F-154F-589F-AE2D1A87E2D6
    private static ReadOnlySpan<byte> CodecGuidNsCodec =>
        [0xB9, 0x1B, 0x8D, 0xCA, 0x0F, 0x00, 0x4F, 0x15, 0x58, 0x9F, 0xAE, 0x2D, 0x1A, 0x87, 0xE2, 0xD6];

    // CODEC_GUID_REMOTEFX: 76772F12-BD72-4463-AFB3-B73C9C6F7886
    private static ReadOnlySpan<byte> CodecGuidRemoteFx =>
        [0x12, 0x2F, 0x77, 0x76, 0x72, 0xBD, 0x63, 0x44, 0xAF, 0xB3, 0xB7, 0x3C, 0x9C, 0x6F, 0x78, 0x86];

    // CODEC_GUID_IMAGE_REMOTEFX: 2744CCD4-9D8A-4E74-803C-0ECBEEA19C54
    private static ReadOnlySpan<byte> CodecGuidImageRemoteFx =>
        [0xD4, 0xCC, 0x44, 0x27, 0x8A, 0x9D, 0x74, 0x4E, 0x80, 0x3C, 0x0E, 0xCB, 0xEE, 0xA1, 0x9C, 0x54];

    public const byte CodecIdNsCodec = 1;
    public const byte CodecIdRemoteFx = 3;
    public const byte CodecIdImageRemoteFx = 4;

    internal const ushort MouseX = 0x0004, MouseHWheel = 0x0100;

    /// <summary>
    /// Builds <c>Client Info PDU</c> with strictly empty Domain/User/Password
    /// (zero virtual machine credential delegation).
    /// </summary>
    public static byte[] BuildClientInfoMcsPayload(HvRdpSessionOptions options, IRdpSecurityLayer? securityLayer = null)
    {
        var writer = new ArrayBufferWriter<byte>(320);

        // INFO_MOUSE (0x01) | INFO_DISABLECTRLALTDEL (0x02) | INFO_UNICODE (0x10) |
        // INFO_MAXIMIZESHELL (0x20) | INFO_LOGONNOTIFY (0x40) | INFO_ENABLEWINDOWSKEY (0x100) |
        // INFO_LOGONERRORS (0x10000) | INFO_MOUSE_HAS_WHEEL (0x20000)
        uint flags = 0x00000001u | 0x00000002u | 0x00000010u | 0x00000020u |
                     0x00000040u | 0x00000100u | 0x00010000u | 0x00020000u;

        if (options.EnhancedMode && options.RedirectAudioInput)
            flags |= 0x00200000u; // INFO_AUDIOCAPTURE
        if (!options.EnhancedMode || !options.RedirectAudioOutput)
            flags |= 0x00080000u; // INFO_NOAUDIOPLAYBACK

        Span<byte> fixedHdr = writer.GetSpan(28);
        fixedHdr[..28].Clear();
        BinaryPrimitives.WriteUInt32LittleEndian(fixedHdr[0..4], 0u); // CodePage
        BinaryPrimitives.WriteUInt32LittleEndian(fixedHdr[4..8], flags);
        // cbDomain..cbWorkingDir = 0 (bytes 8..18), followed by 5 * UTF-16LE NUL terminators (bytes 18..28)
        writer.Advance(28);

        // TS_EXTENDED_INFO_PACKET
        ReadOnlySpan<byte> addrUtf16 = Encoding.Unicode.GetBytes("127.0.0.1\0");
        ReadOnlySpan<byte> dirUtf16 = Encoding.Unicode.GetBytes("C:\\Windows\\System32\\HvRDP.dll\0");

        int prefixBytes = 4 + addrUtf16.Length + 2 + dirUtf16.Length;
        Span<byte> extPrefix = writer.GetSpan(prefixBytes)[..prefixBytes];
        BinaryPrimitives.WriteUInt16LittleEndian(extPrefix[0..2], 0x0002); // AF_INET
        BinaryPrimitives.WriteUInt16LittleEndian(extPrefix[2..4], (ushort)addrUtf16.Length);
        addrUtf16.CopyTo(extPrefix.Slice(4, addrUtf16.Length));
        int off = 4 + addrUtf16.Length;
        BinaryPrimitives.WriteUInt16LittleEndian(extPrefix.Slice(off, 2), (ushort)dirUtf16.Length);
        dirUtf16.CopyTo(extPrefix.Slice(off + 2, dirUtf16.Length));
        writer.Advance(extPrefix.Length);

        // clientTimeZone (172 bytes = TS_TIME_ZONE_INFORMATION)
        Span<byte> tz = writer.GetSpan(172);
        tz[..172].Clear();
        int biasMinutes = -(int)TimeZoneInfo.Local.BaseUtcOffset.TotalMinutes;
        BinaryPrimitives.WriteInt32LittleEndian(tz[0..4], biasMinutes);
        writer.Advance(172);

        // clientSessionId (4) + performanceFlags (4) + cbAutoReconnectCookie (2)
        Span<byte> extTail = writer.GetSpan(10);
        BinaryPrimitives.WriteUInt32LittleEndian(extTail[0..4], 0u);
        // PERF_ENABLE_FONT_SMOOTHING (0x80) | PERF_ENABLE_DESKTOP_COMPOSITION (0x100)
        BinaryPrimitives.WriteUInt32LittleEndian(extTail[4..8], 0x00000180u);
        BinaryPrimitives.WriteUInt16LittleEndian(extTail[8..10], 0);
        writer.Advance(10);

        if (securityLayer is { IsEncrypted: true })
            return securityLayer.WrapSlowPathPayload(SecInfoPkt, writer.WrittenSpan);

        // Basic Security Header (4 bytes): flags = SEC_INFO_PKT (0x0040), flagsHi = 0
        byte[] result = new byte[4 + writer.WrittenCount];
        BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(0, 2), SecInfoPkt);
        BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(2, 2), 0);
        writer.WrittenSpan.CopyTo(result.AsSpan(4));
        return result;
    }

    public static bool IsLicensingPacket(ReadOnlySpan<byte> mcsPayload, IRdpSecurityLayer? securityLayer)
    {
        var s = mcsPayload;
        if (securityLayer is { IsEncrypted: true })
        {
            if (!securityLayer.TryUnwrapSlowPathPayload(ref s, expectSecurityHeader: true, out ushort secFlags))
                return false;
            return (secFlags & SecLicensePkt) != 0;
        }

        if (s.Length < 4)
            return false;
        ushort flags = BinaryPrimitives.ReadUInt16LittleEndian(s[0..2]);
        return (flags & SecLicensePkt) != 0;
    }

    public static byte[] BuildConfirmActiveMcsPayload(
        DemandActiveInfo demand,
        ushort userChannelId,
        HvRdpSessionOptions options,
        IRdpSecurityLayer? securityLayer = null,
        bool wrapWithSecurityLayer = true)
    {
        var caps = new ArrayBufferWriter<byte>(768);
        ushort capCount = 0;

        int desktopW = demand.DesktopWidth > 0 ? demand.DesktopWidth : options.Width;
        int desktopH = demand.DesktopHeight > 0 ? demand.DesktopHeight : options.Height;
        bool ServerSent(ushort capType) => capType < 64 && (demand.ServerCapabilityMask & (1UL << capType)) != 0;

        // 1. General Capability Set (FASTPATH_OUTPUT_SUPPORTED | NO_BITMAP_COMPRESSION_HDR | LONG_CREDENTIALS | AUTORECONNECT | ENC_SALTED_CHECKSUM)
        WriteGeneralCapabilitySet(caps, saltedChecksum: securityLayer?.UseSaltedChecksum ?? true);
        capCount++;

        // 2. Bitmap Capability Set (32-bpp, dynamic resize)
        WriteBitmapCapabilitySet(caps, desktopW, desktopH);
        capCount++;

        // 3. Order Capability Set — ZERO legacy GDI Drawing Orders advertised!
        WriteZeroOrdersCapabilitySet(caps);
        capCount++;

        // 4. Bitmap Cache v2 Capability Set (0 entries — we do not use legacy GDI bitmap cache orders)
        WriteZeroBitmapCacheV2CapabilitySet(caps);
        capCount++;

        // 5. Pointer Capability Set (clamped to server-advertised cache sizes per )
        WritePointerCapabilitySet(caps, demand.ColorPointerCacheSize, demand.NewPointerCacheSize);
        capCount++;

        // 6. Input Capability Set (intersected with server-advertised Input flags)
        WriteInputCapabilitySet(caps, options.EnhancedMode, demand.ServerInputFlags);
        capCount++;

        // 7. Brush Capability Set (BRUSH_DEFAULT = 0)
        WriteUInt32Cap(caps, CapTypeBrush, 0u);
        capCount++;

        // 8. Glyph Cache Capability Set (GLYPH_SUPPORT_NONE = 0)
        WriteZeroGlyphCacheCapabilitySet(caps);
        capCount++;

        // 9. Virtual Channel Capability Set (VCCAPS_NO_COMPR, chunk = 1600)
        WriteVirtualChannelCapabilitySet(caps);
        capCount++;

        // 10. Sound Capability Set (mandatory baseline)
        WriteUInt32Cap(caps, CapTypeSound, 0u);
        capCount++;

        // 11. Share Capability Set (mandatory baseline: nodeId = 0, pad = 0)
        WriteUInt32Cap(caps, CapTypeShare, 0u);
        capCount++;

        // 12. Font Capability Set (FONTSUPPORT_FONTLIST = 0x0001)
        WriteUInt32Cap(caps, CapTypeFont, 0x00000001u);
        capCount++;

        // 13. Control Capability Set (mandatory baseline: controlInterest = 2, detachInterest = 2)
        WriteControlCapabilitySet(caps);
        capCount++;

        // 14. Color Cache Capability Set (mandatory baseline: colorTableCacheSize = 6)
        WriteUInt32Cap(caps, CapTypeColorCache, 0x00000006u);
        capCount++;

        // 15. Window Activation Capability Set (mandatory baseline: 12 zeroed bytes)
        WriteWindowActivationCapabilitySet(caps);
        capCount++;

        // 16. Offscreen Bitmap Cache Capability Set (disabled = 0)
        WriteOffscreenCapabilitySet(caps);
        capCount++;

        // Optional RDP 7/8/10 capability sets: advertised strictly when offered by server Demand Active
        if (ServerSent(CapTypeLargePointer) && (demand.ServerLargePointerFlags & 0x0003) != 0)
        {
            WriteLargePointerCapabilitySet(caps, (ushort)(demand.ServerLargePointerFlags & 0x0003));
            capCount++;
        }

        if (ServerSent(CapTypeMultiFragmentUpdate))
        {
            uint maxFrag = Math.Clamp(Math.Max(demand.ServerMultifragMaxRequestSize, 8u * 1024u * 1024u), 65535u, 8u * 1024u * 1024u);
            WriteUInt32Cap(caps, CapTypeMultiFragmentUpdate, maxFrag);
            capCount++;
        }

        if (ServerSent(CapTypeSurfaceCommands))
        {
            WriteSurfaceCommandsCapabilitySet(caps);
            capCount++;
        }

        if (ServerSent(CapTypeBitmapCodecs))
        {
            WriteBitmapCodecsCapabilitySet(caps);
            capCount++;
        }

        if (ServerSent(CapTypeFrameAcknowledge))
        {
            WriteUInt32Cap(caps, CapTypeFrameAcknowledge, 2u);
            capCount++;
        }

        ReadOnlySpan<byte> sourceDesc = "MSTSC\0"u8;
        int combinedCapsLen = 4 + caps.WrittenCount;
        int pduTotalLen = 6 + 4 + 2 + 2 + 2 + sourceDesc.Length + combinedCapsLen;

        byte[] pdu = new byte[pduTotalLen];
        Span<byte> s = pdu;
        BinaryPrimitives.WriteUInt16LittleEndian(s[0..2], checked((ushort)pduTotalLen));
        BinaryPrimitives.WriteUInt16LittleEndian(s[2..4], (ushort)(PduTypeConfirmActive | TsProtocolVersion));
        BinaryPrimitives.WriteUInt16LittleEndian(s[4..6], userChannelId);

        BinaryPrimitives.WriteUInt32LittleEndian(s[6..10], demand.ShareId);
        BinaryPrimitives.WriteUInt16LittleEndian(s[10..12], 0x03EA); // originatorId = SERVER_CHANNEL_ID
        BinaryPrimitives.WriteUInt16LittleEndian(s[12..14], (ushort)sourceDesc.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(s[14..16], checked((ushort)combinedCapsLen));

        sourceDesc.CopyTo(s.Slice(16, sourceDesc.Length));
        int capStart = 16 + sourceDesc.Length;
        BinaryPrimitives.WriteUInt16LittleEndian(s.Slice(capStart, 2), capCount);
        BinaryPrimitives.WriteUInt16LittleEndian(s.Slice(capStart + 2, 2), 0);
        caps.WrittenSpan.CopyTo(s[(capStart + 4)..]);

        return wrapWithSecurityLayer ? WrapShareControlIfEncrypted(pdu, securityLayer) : pdu;
    }

    public static byte[] BuildSynchronizeMcsPayload(uint shareId, ushort userChannelId, IRdpSecurityLayer? securityLayer = null)
    {
        Span<byte> body = stackalloc byte[4];
        BinaryPrimitives.WriteUInt16LittleEndian(body[0..2], 1); // messageType = SYNCMSGTYPE_SYNC
        BinaryPrimitives.WriteUInt16LittleEndian(body[2..4], userChannelId);
        return BuildShareDataPdu(shareId, userChannelId, PduType2Synchronize, body, securityLayer);
    }

    public static byte[] BuildControlMcsPayload(uint shareId, ushort userChannelId, ushort action, IRdpSecurityLayer? securityLayer = null)
    {
        // CTRLACTION_COOPERATE = 0x0004, CTRLACTION_REQUEST_CONTROL = 0x0001
        Span<byte> body = stackalloc byte[8];
        BinaryPrimitives.WriteUInt16LittleEndian(body[0..2], action);
        BinaryPrimitives.WriteUInt16LittleEndian(body[2..4], 0); // grantId
        BinaryPrimitives.WriteUInt32LittleEndian(body[4..8], 0u); // controlId
        return BuildShareDataPdu(shareId, userChannelId, PduType2Control, body, securityLayer);
    }

    public static byte[] BuildFontListMcsPayload(uint shareId, ushort userChannelId, IRdpSecurityLayer? securityLayer = null)
    {
        Span<byte> body = stackalloc byte[8];
        BinaryPrimitives.WriteUInt16LittleEndian(body[0..2], 0); // numberFonts
        BinaryPrimitives.WriteUInt16LittleEndian(body[2..4], 0); // totalNumFonts
        BinaryPrimitives.WriteUInt16LittleEndian(body[4..6], 0x0003); // listFlags = FONTLIST_FIRST | FONTLIST_LAST
        BinaryPrimitives.WriteUInt16LittleEndian(body[6..8], 0x0032); // entrySize = 50
        return BuildShareDataPdu(shareId, userChannelId, PduType2FontList, body, securityLayer);
    }

    public static byte[] BuildSurfaceFrameAcknowledgeMcsPayload(uint shareId, ushort userChannelId, uint frameId, IRdpSecurityLayer? securityLayer = null)
    {
        // PDUTYPE2_FRAME_ACKNOWLEDGE = 0x38 (56)
        Span<byte> body = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(body, frameId);
        return BuildShareDataPdu(shareId, userChannelId, 0x38, body, securityLayer);
    }

    internal static int WriteSurfaceFrameAcknowledge(uint shareId, ushort userChannelId, uint frameId, Span<byte> destination)
    {
        Span<byte> body = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(body, frameId);
        return WriteShareDataPdu(shareId, userChannelId, 0x38, body, destination);
    }

    public static byte[] BuildAutoDetectResponseShareDataPayload(uint shareId, ushort userChannelId, ReadOnlySpan<byte> autoDetectResponse, IRdpSecurityLayer? securityLayer = null)
    {
        return BuildShareDataPdu(shareId, userChannelId, PduType2AutodetectResponse, autoDetectResponse, securityLayer);
    }

    internal static int WriteAutoDetectResponse(uint shareId, ushort userChannelId, ReadOnlySpan<byte> response, Span<byte> destination)
        => WriteShareDataPdu(shareId, userChannelId, PduType2AutodetectResponse, response, destination);

    private static byte[] BuildShareDataPdu(
        uint shareId,
        ushort userChannelId,
        byte pduType2,
        ReadOnlySpan<byte> body,
        IRdpSecurityLayer? securityLayer)
    {
        byte[] pdu = new byte[18 + body.Length];
        WriteShareDataPdu(shareId, userChannelId, pduType2, body, pdu);
        return WrapShareControlIfEncrypted(pdu, securityLayer);
    }

    private static int WriteShareDataPdu(uint shareId, ushort userChannelId, byte pduType2, ReadOnlySpan<byte> body, Span<byte> s)
    {
        int totalLen = 18 + body.Length;

        BinaryPrimitives.WriteUInt16LittleEndian(s[0..2], checked((ushort)totalLen));
        BinaryPrimitives.WriteUInt16LittleEndian(s[2..4], (ushort)(PduTypeData | TsProtocolVersion));
        BinaryPrimitives.WriteUInt16LittleEndian(s[4..6], userChannelId);

        BinaryPrimitives.WriteUInt32LittleEndian(s[6..10], shareId);
        s[10] = 0; // pad1
        s[11] = 1; // STREAM_LOW
        BinaryPrimitives.WriteUInt16LittleEndian(s[12..14], checked((ushort)(body.Length + 4)));
        s[14] = pduType2;
        s[15] = 0; // compressedType = 0
        BinaryPrimitives.WriteUInt16LittleEndian(s[16..18], 0);
        body.CopyTo(s[18..]);
        return totalLen;
    }

    private static byte[] WrapShareControlIfEncrypted(byte[] clearPdu, IRdpSecurityLayer? securityLayer)
    {
        if (securityLayer is { IsEncrypted: true })
            return securityLayer.WrapSlowPathPayload(0, clearPdu);
        return clearPdu;
    }

    private static bool ValidateLicenseBody(ReadOnlySpan<byte> body)
        => LicensePreamble.IsValidServerLicensingPreamble(body);
}

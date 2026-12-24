using System.Buffers;
using System.Buffers.Binary;
using System.Text;

namespace HvRDP.Protocol;

/// <summary>
/// Pluggable Standard RDP Security hook (used only when inner X.224 selected <c>PROTOCOL_RDP</c>, e.g. Linux <c>xrdp</c> in M4).
/// When <c>null</c> (<c>HYBRID</c> / <c>SSL</c>), zero inner RC4/MAC headers are emitted after <c>Client Info PDU</c>.
/// </summary>
internal interface IRdpSecurityLayer
{
    bool IsEncrypted { get; }
    bool UseSaltedChecksum { get; }
    byte[] WrapSlowPathPayload(ushort secFlags, ReadOnlySpan<byte> clearPayload);
    bool TryUnwrapSlowPathPayload(ref ReadOnlySpan<byte> payload, bool expectSecurityHeader, out ushort secFlags);
    byte[] WrapFastPathInput(byte numEvents, ReadOnlySpan<byte> clearEvents);
    bool TryUnwrapFastPathOutput(byte encryptionFlags, ref ReadOnlySpan<byte> payload);
}

internal readonly record struct DemandActiveInfo(
    uint ShareId,
    int DesktopWidth,
    int DesktopHeight,
    bool ServerSupportsUnicodeInput,
    bool ServerSupportsRelativePointer,
    bool ServerSupportsFastPathInput,
    bool ServerSupportsRefreshRect,
    bool ServerSupportsSuppressOutput,
    ushort ColorPointerCacheSize,
    ushort NewPointerCacheSize,
    ushort ServerInputFlags = 0x013D,
    ulong ServerCapabilityMask = 0xFFFFFFFFFFFFFFFFUL,
    ushort ServerLargePointerFlags = 0x0003,
    uint ServerMultifragMaxRequestSize = 0);

internal enum SlowPathDataPduKind : byte
{
    None = 0,
    DemandActive = 1,
    DeactivateAll = 2,
    Synchronize = 3,
    Control = 4,
    FontMap = 5,
    Update = 6,
    SetErrorInfo = 7,
    SaveSessionInfo = 8,
    AutoDetectRequest = 9,
    AutoDetectResponse = 10,
    Licensing = 11,
}

internal readonly record struct ParsedSlowPathPdu(
    SlowPathDataPduKind Kind,
    DemandActiveInfo DemandActive,
    uint ErrorInfoCode,
    uint SaveSessionInfoType,
    ReadOnlyMemory<byte> UpdatePayload);

/// <summary>
/// Sans-I/O RDP Licensing, Client Info, Capability Exchange (<c>Demand Active</c> / <c>Confirm Active</c>),
/// Connection Finalization (<c>Synchronize</c>, <c>Control</c>, <c>FontList</c>), and Slow-Path Share Data PDUs.
/// Strictly advertises <b>0 legacy GDI Drawing Orders</b> per Section 10 Hardening Matrix.
/// </summary>
internal static class RdpActivationAndPdu
{
    public const ushort SecEncrypt = 0x0008;
    public const ushort SecInfoPkt = 0x0040;
    public const ushort SecLicensePkt = 0x0080;
    public const ushort SecLicenseEncryptCs = 0x0200;
    public const ushort SecSecureChecksum = 0x0800;
    public const ushort SecAutodetectReq = 0x1000;
    public const ushort SecAutodetectRsp = 0x2000;
    public const ushort SecHeartbeat = 0x4000;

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

    // Codec GUIDs (MS-RDPRFX / MS-RDPNSC)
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

    /// <summary>
    /// Builds <c>Client Info PDU</c> (<c>MS-RDPBCGR §2.2.1.11</c>) with strictly empty Domain/User/Password
    /// (zero guest credential delegation).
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

    public static bool TryParseSlowPathIoPayloads(
        ReadOnlyMemory<byte> mcsPayload,
        bool expectBasicSecurityHeader,
        IRdpSecurityLayer? securityLayer,
        out bool isLicensingValid,
        List<ParsedSlowPathPdu> results)
    {
        isLicensingValid = false;
        results.Clear();

        ReadOnlySpan<byte> s = mcsPayload.Span;
        int baseOffset = 0;

        if (securityLayer is { IsEncrypted: true })
        {
            byte[] copy = s.ToArray();
            ReadOnlySpan<byte> unwrapped = copy;
            if (!securityLayer.TryUnwrapSlowPathPayload(ref unwrapped, expectSecurityHeader: expectBasicSecurityHeader, out ushort secFlags))
                return false;

            if ((secFlags & (SecLicensePkt | SecLicenseEncryptCs)) != 0)
            {
                isLicensingValid = RdpClientLicensing.IsValidServerLicensingPreamble(unwrapped);
                if (isLicensingValid)
                    results.Add(new ParsedSlowPathPdu(SlowPathDataPduKind.Licensing, default, 0, 0, unwrapped.ToArray()));
                return isLicensingValid;
            }

            if ((secFlags & SecAutodetectReq) != 0)
            {
                results.Add(new ParsedSlowPathPdu(SlowPathDataPduKind.AutoDetectRequest, default, 0, 0, unwrapped.ToArray()));
                return true;
            }

            if ((secFlags & SecAutodetectRsp) != 0)
            {
                results.Add(new ParsedSlowPathPdu(SlowPathDataPduKind.AutoDetectResponse, default, 0, 0, unwrapped.ToArray()));
                return true;
            }

            if ((secFlags & SecHeartbeat) != 0)
                return true;

            mcsPayload = unwrapped.ToArray();
            s = mcsPayload.Span;
            baseOffset = 0;
        }
        else if (expectBasicSecurityHeader && s.Length >= 4)
        {
            // [MS-RDPBCGR §2.2.8.1.1.2.1]: TS_SECURITY_HEADER.flagsHi (bytes 2..4) is unused and MUST be
            // ignored on receipt (e.g. Linux xrdp populates flagsHi with the licensing PDU byte length).
            ushort secFlags = BinaryPrimitives.ReadUInt16LittleEndian(s[0..2]);
            if ((secFlags & (SecLicensePkt | SecLicenseEncryptCs)) != 0 &&
                (secFlags & ~(SecLicensePkt | SecLicenseEncryptCs)) == 0 &&
                RdpClientLicensing.IsValidServerLicensingPreamble(s[4..]))
            {
                isLicensingValid = true;
                results.Add(new ParsedSlowPathPdu(SlowPathDataPduKind.Licensing, default, 0, 0, mcsPayload[4..]));
                return true;
            }

            ushort secondWord = BinaryPrimitives.ReadUInt16LittleEndian(s[2..4]);
            bool looksLikeShareControl = s.Length == secFlags && (secondWord & 0xFFF0) == TsProtocolVersion;
            if (!looksLikeShareControl &&
                (secFlags & (SecAutodetectReq | SecAutodetectRsp | SecHeartbeat)) != 0 &&
                (secFlags & ~(SecAutodetectReq | SecAutodetectRsp | SecHeartbeat)) == 0)
            {
                if ((secFlags & SecAutodetectReq) != 0)
                    results.Add(new ParsedSlowPathPdu(SlowPathDataPduKind.AutoDetectRequest, default, 0, 0, mcsPayload[4..]));
                else if ((secFlags & SecAutodetectRsp) != 0)
                    results.Add(new ParsedSlowPathPdu(SlowPathDataPduKind.AutoDetectResponse, default, 0, 0, mcsPayload[4..]));
                return true;
            }
        }

        if (s.Length < 4)
            return false;

        while (s.Length > 3)
        {
            ushort totalLength = BinaryPrimitives.ReadUInt16LittleEndian(s[0..2]);

            // T.128 Flow Control PDU (totalLength == 0x8000, 8 bytes total) — ignore per FreeRDP rdp_read_share_control_header
            if (totalLength == 0x8000)
            {
                if (s.Length < 8)
                    return false;
                s = s[8..];
                baseOffset += 8;
                continue;
            }

            if (totalLength < 4 || totalLength > s.Length)
                return false;

            ushort pduTypeField = BinaryPrimitives.ReadUInt16LittleEndian(s[2..4]);
            int ctrlHeaderLen = totalLength > 5 ? 6 : 4;
            if (totalLength < ctrlHeaderLen)
                return false;

            ushort pduType = (ushort)(pduTypeField & 0x000F);
            switch (pduType)
            {
                case PduTypeDemandActive:
                    if (!TryParseDemandActiveBody(s.Slice(ctrlHeaderLen, totalLength - ctrlHeaderLen), out var demand))
                        return false;
                    results.Add(new ParsedSlowPathPdu(SlowPathDataPduKind.DemandActive, demand, 0, 0, ReadOnlyMemory<byte>.Empty));
                    break;

                case PduTypeDeactivateAll:
                    results.Add(new ParsedSlowPathPdu(SlowPathDataPduKind.DeactivateAll, default, 0, 0, ReadOnlyMemory<byte>.Empty));
                    break;

                case PduTypeData:
                {
                    if (totalLength < 18)
                        return false;

                    // Share Data Header: shareId(4), pad1(1), streamId(1), uncompressedLen(2), pduType2(1), compressedType(1), compressedLen(2)
                    byte pduType2 = s[14];
                    byte compressedType = s[15];
                    if ((compressedType & 0x20) != 0)
                    {
                        // Bulk MPPC compression is explicitly disabled in our General Capability Set; reject unexpected compressed ShareData.
                        return false;
                    }

                    ReadOnlySpan<byte> dataBody = s.Slice(18, totalLength - 18);
                    int dataBodyOffset = baseOffset + 18;

                    switch (pduType2)
                    {
                        case PduType2Synchronize:
                            results.Add(new ParsedSlowPathPdu(SlowPathDataPduKind.Synchronize, default, 0, 0, ReadOnlyMemory<byte>.Empty));
                            break;

                        case PduType2Control:
                            results.Add(new ParsedSlowPathPdu(SlowPathDataPduKind.Control, default, 0, 0, ReadOnlyMemory<byte>.Empty));
                            break;

                        case PduType2FontMap:
                            results.Add(new ParsedSlowPathPdu(SlowPathDataPduKind.FontMap, default, 0, 0, ReadOnlyMemory<byte>.Empty));
                            break;

                        case PduType2SetErrorInfo:
                            if (dataBody.Length < 4)
                                return false;
                            uint errInfo = BinaryPrimitives.ReadUInt32LittleEndian(dataBody[0..4]);
                            results.Add(new ParsedSlowPathPdu(SlowPathDataPduKind.SetErrorInfo, default, errInfo, 0, ReadOnlyMemory<byte>.Empty));
                            break;

                        case PduType2SaveSessionInfo:
                            if (dataBody.Length < 4)
                                return false;
                            uint infoType = BinaryPrimitives.ReadUInt32LittleEndian(dataBody[0..4]);
                            results.Add(new ParsedSlowPathPdu(SlowPathDataPduKind.SaveSessionInfo, default, 0, infoType, ReadOnlyMemory<byte>.Empty));
                            break;

                        case PduType2Update:
                            results.Add(new ParsedSlowPathPdu(
                                SlowPathDataPduKind.Update,
                                default,
                                0,
                                0,
                                mcsPayload.Slice(dataBodyOffset, totalLength - 18)));
                            break;

                        case PduType2AutodetectRequest:
                            results.Add(new ParsedSlowPathPdu(
                                SlowPathDataPduKind.AutoDetectRequest,
                                default,
                                0,
                                0,
                                mcsPayload.Slice(dataBodyOffset, totalLength - 18)));
                            break;

                        case PduType2AutodetectResponse:
                            results.Add(new ParsedSlowPathPdu(
                                SlowPathDataPduKind.AutoDetectResponse,
                                default,
                                0,
                                0,
                                mcsPayload.Slice(dataBodyOffset, totalLength - 18)));
                            break;

                        default:
                            results.Add(new ParsedSlowPathPdu(SlowPathDataPduKind.None, default, 0, 0, ReadOnlyMemory<byte>.Empty));
                            break;
                    }
                    break;
                }

                default:
                    results.Add(new ParsedSlowPathPdu(SlowPathDataPduKind.None, default, 0, 0, ReadOnlyMemory<byte>.Empty));
                    break;
            }

            s = s[totalLength..];
            baseOffset += totalLength;
        }

        return true;
    }

    public static bool TryParseSlowPathIoPayload(
        ReadOnlyMemory<byte> mcsPayload,
        bool expectBasicSecurityHeader,
        IRdpSecurityLayer? securityLayer,
        out bool isLicensingValid,
        out ParsedSlowPathPdu parsed)
    {
        var list = new List<ParsedSlowPathPdu>(2);
        if (!TryParseSlowPathIoPayloads(mcsPayload, expectBasicSecurityHeader, securityLayer, out isLicensingValid, list))
        {
            parsed = default;
            return false;
        }

        parsed = list.Count > 0 ? list[0] : default;
        return true;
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

        // 5. Pointer Capability Set (clamped to server-advertised cache sizes per MS-RDPBCGR §2.2.7.1.5)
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

    public static byte[] BuildAutoDetectResponseShareDataPayload(uint shareId, ushort userChannelId, ReadOnlySpan<byte> autoDetectResponse, IRdpSecurityLayer? securityLayer = null)
    {
        return BuildShareDataPdu(shareId, userChannelId, PduType2AutodetectResponse, autoDetectResponse, securityLayer);
    }

    private static byte[] BuildShareDataPdu(
        uint shareId,
        ushort userChannelId,
        byte pduType2,
        ReadOnlySpan<byte> body,
        IRdpSecurityLayer? securityLayer)
    {
        int totalLen = 18 + body.Length;
        byte[] pdu = new byte[totalLen];
        Span<byte> s = pdu;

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

        return WrapShareControlIfEncrypted(pdu, securityLayer);
    }

    private static byte[] WrapShareControlIfEncrypted(byte[] clearPdu, IRdpSecurityLayer? securityLayer)
    {
        if (securityLayer is { IsEncrypted: true })
            return securityLayer.WrapSlowPathPayload(0, clearPdu);
        return clearPdu;
    }

    private static bool ValidateLicenseBody(ReadOnlySpan<byte> body)
        => RdpClientLicensing.IsValidServerLicensingPreamble(body);

    private static bool TryParseDemandActiveBody(ReadOnlySpan<byte> body, out DemandActiveInfo info)
    {
        info = default;
        if (body.Length < 8)
            return false;

        uint shareId = BinaryPrimitives.ReadUInt32LittleEndian(body[0..4]);
        ushort lenSource = BinaryPrimitives.ReadUInt16LittleEndian(body[4..6]);
        ushort lenCaps = BinaryPrimitives.ReadUInt16LittleEndian(body[6..8]);

        // Note: Demand Active ends with a trailing 4-byte sessionId after combinedCapabilities.
        if (8L + lenSource + 4L > body.Length)
            return false;

        ReadOnlySpan<byte> capsArea = body[(8 + lenSource)..];
        if (capsArea.Length < 4)
            return false;

        ushort numCaps = BinaryPrimitives.ReadUInt16LittleEndian(capsArea[0..2]);
        ReadOnlySpan<byte> cursor = capsArea[4..];
        if (lenCaps >= 4 && lenCaps - 4 <= cursor.Length)
            cursor = cursor[..(lenCaps - 4)];

        int desktopW = 0;
        int desktopH = 0;
        bool supportsUnicode = false;
        bool supportsRelMouse = false;
        bool supportsFastPathIn = false;
        bool supportsRefreshRect = false;
        bool supportsSuppressOut = false;
        ushort colorPtrCache = 20;
        ushort newPtrCache = 0;
        ushort serverInputFlags = 0x0001;
        ulong serverCapMask = 0;
        ushort serverLargePtrFlags = 0;
        uint serverMultifragMax = 0;

        for (int i = 0; i < numCaps && !cursor.IsEmpty; i++)
        {
            if (cursor.Length < 4)
                return false;

            ushort capType = BinaryPrimitives.ReadUInt16LittleEndian(cursor[0..2]);
            ushort capLen = BinaryPrimitives.ReadUInt16LittleEndian(cursor[2..4]);
            if (capLen < 4 || capLen > cursor.Length)
                return false;

            if (capType < 64)
                serverCapMask |= 1UL << capType;

            ReadOnlySpan<byte> capData = cursor.Slice(4, capLen - 4);
            cursor = cursor[capLen..];

            switch (capType)
            {
                case CapTypeGeneral:
                    if (capData.Length >= 18)
                    {
                        supportsRefreshRect = capData[16] != 0;
                        supportsSuppressOut = capData[17] != 0;
                    }
                    break;

                case CapTypeBitmap:
                    if (capData.Length >= 12)
                    {
                        desktopW = BinaryPrimitives.ReadUInt16LittleEndian(capData[8..10]);
                        desktopH = BinaryPrimitives.ReadUInt16LittleEndian(capData[10..12]);
                    }
                    break;

                case CapTypePointer:
                    if (capData.Length >= 4)
                        colorPtrCache = BinaryPrimitives.ReadUInt16LittleEndian(capData[2..4]);
                    if (capData.Length >= 6)
                        newPtrCache = BinaryPrimitives.ReadUInt16LittleEndian(capData[4..6]);
                    break;

                case CapTypeInput:
                    if (capData.Length >= 2)
                    {
                        ushort inFlags = BinaryPrimitives.ReadUInt16LittleEndian(capData[0..2]);
                        serverInputFlags = inFlags;
                        supportsFastPathIn = (inFlags & (0x0008 | 0x0020)) != 0;
                        supportsUnicode = (inFlags & 0x0010) != 0;
                        supportsRelMouse = (inFlags & 0x0080) != 0;
                    }
                    break;

                case CapTypeLargePointer:
                    if (capData.Length >= 2)
                        serverLargePtrFlags = BinaryPrimitives.ReadUInt16LittleEndian(capData[0..2]);
                    break;

                case CapTypeMultiFragmentUpdate:
                    if (capData.Length >= 4)
                        serverMultifragMax = BinaryPrimitives.ReadUInt32LittleEndian(capData[0..4]);
                    break;
            }
        }

        if (desktopW > HvRdpLimits.MaxSurfaceDimension || desktopH > HvRdpLimits.MaxSurfaceDimension)
            return false;

        info = new DemandActiveInfo(
            shareId,
            desktopW,
            desktopH,
            supportsUnicode,
            supportsRelMouse,
            supportsFastPathIn,
            supportsRefreshRect,
            supportsSuppressOut,
            colorPtrCache,
            newPtrCache,
            serverInputFlags,
            serverCapMask,
            serverLargePtrFlags,
            serverMultifragMax);
        return true;
    }

    private static void WriteGeneralCapabilitySet(IBufferWriter<byte> w, bool saltedChecksum)
    {
        Span<byte> s = w.GetSpan(24);
        s[..24].Clear();
        BinaryPrimitives.WriteUInt16LittleEndian(s[0..2], CapTypeGeneral);
        BinaryPrimitives.WriteUInt16LittleEndian(s[2..4], 24);
        BinaryPrimitives.WriteUInt16LittleEndian(s[4..6], 0x0001); // OSMAJORTYPE_WINDOWS
        BinaryPrimitives.WriteUInt16LittleEndian(s[6..8], 0x0003); // OSMINORTYPE_WINDOWS_NT
        BinaryPrimitives.WriteUInt16LittleEndian(s[8..10], 0x0200); // TS_CAPS_PROTOCOLVERSION
        // extraFlags: FASTPATH_OUTPUT_SUPPORTED (0x0001) | LONG_CREDENTIALS_SUPPORTED (0x0004) |
        // AUTORECONNECT_SUPPORTED (0x0008) | ENC_SALTED_CHECKSUM (0x0010) | NO_BITMAP_COMPRESSION_HDR (0x0400)
        ushort extra = (ushort)(0x0001 | 0x0004 | 0x0008 | 0x0400 | (saltedChecksum ? 0x0010 : 0));
        BinaryPrimitives.WriteUInt16LittleEndian(s[14..16], extra);
        w.Advance(24);
    }

    private static void WriteBitmapCapabilitySet(IBufferWriter<byte> w, int width, int height)
    {
        Span<byte> s = w.GetSpan(28);
        s[..28].Clear();
        BinaryPrimitives.WriteUInt16LittleEndian(s[0..2], CapTypeBitmap);
        BinaryPrimitives.WriteUInt16LittleEndian(s[2..4], 28);
        BinaryPrimitives.WriteUInt16LittleEndian(s[4..6], 32); // preferredBitsPerPixel = 32
        BinaryPrimitives.WriteUInt16LittleEndian(s[6..8], 1);  // receive1BitPerPixel
        BinaryPrimitives.WriteUInt16LittleEndian(s[8..10], 1); // receive4BitsPerPixel
        BinaryPrimitives.WriteUInt16LittleEndian(s[10..12], 1); // receive8BitsPerPixel
        BinaryPrimitives.WriteUInt16LittleEndian(s[12..14], (ushort)Math.Clamp(width, 1, HvRdpLimits.MaxSurfaceDimension));
        BinaryPrimitives.WriteUInt16LittleEndian(s[14..16], (ushort)Math.Clamp(height, 1, HvRdpLimits.MaxSurfaceDimension));
        BinaryPrimitives.WriteUInt16LittleEndian(s[18..20], 1); // desktopResizeFlag = TRUE
        BinaryPrimitives.WriteUInt16LittleEndian(s[20..22], 1); // bitmapCompressionFlag = TRUE (RLE)
        s[23] = 0x0E; // drawingFlags: ALLOW_DYNAMIC_COLOR_FIDELITY | ALLOW_COLOR_SUBSAMPLING | ALLOW_SKIP_ALPHA
        BinaryPrimitives.WriteUInt16LittleEndian(s[24..26], 1); // multipleRectangleSupport = TRUE
        w.Advance(28);
    }

    private static void WriteZeroOrdersCapabilitySet(IBufferWriter<byte> w)
    {
        // 88 bytes total: orderSupport[32] (bytes 36..68) is 100% zeros (zero GDI Drawing Orders!).
        // MS-RDPBCGR §2.2.7.1.3 mandates NEGOTIATEORDERSUPPORT (0x0002) | ZEROBOUNDSDELTASSUPPORT (0x0008) in orderFlags (bytes 34..36).
        Span<byte> s = w.GetSpan(88);
        s[..88].Clear();
        BinaryPrimitives.WriteUInt16LittleEndian(s[0..2], CapTypeOrder);
        BinaryPrimitives.WriteUInt16LittleEndian(s[2..4], 88);
        BinaryPrimitives.WriteUInt16LittleEndian(s[24..26], 1);      // desktopSaveXGranularity = 1
        BinaryPrimitives.WriteUInt16LittleEndian(s[26..28], 20);     // desktopSaveYGranularity = 20
        BinaryPrimitives.WriteUInt16LittleEndian(s[30..32], 1);      // maximumOrderLevel = ORD_LEVEL_1_ORDERS
        BinaryPrimitives.WriteUInt16LittleEndian(s[32..34], 0);      // numberFonts = 0
        BinaryPrimitives.WriteUInt16LittleEndian(s[34..36], 0x002A); // NEGOTIATEORDERSUPPORT | ZEROBOUNDSDELTASSUPPORT | COLORINDEXSUPPORT
        BinaryPrimitives.WriteUInt32LittleEndian(s[76..80], 230400u); // desktopSaveSize
        w.Advance(88);
    }

    private static void WriteZeroBitmapCacheV2CapabilitySet(IBufferWriter<byte> w)
    {
        Span<byte> s = w.GetSpan(40);
        s[..40].Clear();
        BinaryPrimitives.WriteUInt16LittleEndian(s[0..2], CapTypeBitmapCacheV2);
        BinaryPrimitives.WriteUInt16LittleEndian(s[2..4], 40);
        w.Advance(40);
    }

    private static void WriteControlCapabilitySet(IBufferWriter<byte> w)
    {
        Span<byte> s = w.GetSpan(12);
        s[..12].Clear();
        BinaryPrimitives.WriteUInt16LittleEndian(s[0..2], CapTypeControl);
        BinaryPrimitives.WriteUInt16LittleEndian(s[2..4], 12);
        BinaryPrimitives.WriteUInt16LittleEndian(s[8..10], 2);  // controlInterest = CONTROLPRIORITY_NEVER
        BinaryPrimitives.WriteUInt16LittleEndian(s[10..12], 2); // detachInterest = CONTROLPRIORITY_NEVER
        w.Advance(12);
    }

    private static void WriteWindowActivationCapabilitySet(IBufferWriter<byte> w)
    {
        Span<byte> s = w.GetSpan(12);
        s[..12].Clear();
        BinaryPrimitives.WriteUInt16LittleEndian(s[0..2], CapTypeActivation);
        BinaryPrimitives.WriteUInt16LittleEndian(s[2..4], 12);
        w.Advance(12);
    }

    private static void WritePointerCapabilitySet(IBufferWriter<byte> w, ushort serverColorCacheSize, ushort serverPointerCacheSize)
    {
        ushort colorCache = Math.Min((ushort)128, Math.Max((ushort)1, serverColorCacheSize));
        ushort ptrCache = Math.Min((ushort)128, serverPointerCacheSize);

        Span<byte> s = w.GetSpan(10);
        BinaryPrimitives.WriteUInt16LittleEndian(s[0..2], CapTypePointer);
        BinaryPrimitives.WriteUInt16LittleEndian(s[2..4], 10);
        BinaryPrimitives.WriteUInt16LittleEndian(s[4..6], 1); // colorPointerFlag = TRUE
        BinaryPrimitives.WriteUInt16LittleEndian(s[6..8], colorCache);
        BinaryPrimitives.WriteUInt16LittleEndian(s[8..10], ptrCache);
        w.Advance(10);
    }

    private static void WriteLargePointerCapabilitySet(IBufferWriter<byte> w, ushort flags)
    {
        Span<byte> s = w.GetSpan(6);
        BinaryPrimitives.WriteUInt16LittleEndian(s[0..2], CapTypeLargePointer);
        BinaryPrimitives.WriteUInt16LittleEndian(s[2..4], 6);
        BinaryPrimitives.WriteUInt16LittleEndian(s[4..6], flags);
        w.Advance(6);
    }

    internal const ushort MouseX = 0x0004, MouseHWheel = 0x0100;

    private static void WriteInputCapabilitySet(IBufferWriter<byte> w, bool enhancedMode, ushort serverInputFlags)
    {
        Span<byte> s = w.GetSpan(88);
        s[..88].Clear();
        BinaryPrimitives.WriteUInt16LittleEndian(s[0..2], CapTypeInput);
        BinaryPrimitives.WriteUInt16LittleEndian(s[2..4], 88);

        // SCANCODES (0x0001) | MOUSEX (0x0004) | FASTPATH_INPUT (0x0008) | UNICODE (0x0010) |
        // FASTPATH_INPUT2 (0x0020) | MOUSE_HWHEEL (0x0100) | (enhanced: MOUSE_RELATIVE 0x0080)
        ushort desired = 0x0001;
        if ((serverInputFlags & (0x0008 | 0x0020)) != 0)
            desired |= 0x0008 | 0x0020;
        desired |= (ushort)(serverInputFlags & (MouseX | MouseHWheel));
        if ((serverInputFlags & 0x0010) != 0)
            desired |= 0x0010;
        if (enhancedMode && (serverInputFlags & 0x0080) != 0)
            desired |= 0x0080;

        BinaryPrimitives.WriteUInt16LittleEndian(s[4..6], desired);
        BinaryPrimitives.WriteUInt32LittleEndian(s[8..12], 0x00000409u); // keyboardLayout
        BinaryPrimitives.WriteUInt32LittleEndian(s[12..16], 4u);         // keyboardType
        BinaryPrimitives.WriteUInt32LittleEndian(s[16..20], 0u);         // keyboardSubType
        BinaryPrimitives.WriteUInt32LittleEndian(s[20..24], 12u);        // keyboardFunctionKey
        w.Advance(88);
    }

    private static void WriteZeroGlyphCacheCapabilitySet(IBufferWriter<byte> w)
    {
        Span<byte> s = w.GetSpan(52);
        s[..52].Clear();
        BinaryPrimitives.WriteUInt16LittleEndian(s[0..2], CapTypeGlyphCache);
        BinaryPrimitives.WriteUInt16LittleEndian(s[2..4], 52);
        w.Advance(52);
    }

    private static void WriteOffscreenCapabilitySet(IBufferWriter<byte> w)
    {
        Span<byte> s = w.GetSpan(12);
        s[..12].Clear();
        BinaryPrimitives.WriteUInt16LittleEndian(s[0..2], CapTypeOffscreenCache);
        BinaryPrimitives.WriteUInt16LittleEndian(s[2..4], 12);
        w.Advance(12);
    }

    private static void WriteVirtualChannelCapabilitySet(IBufferWriter<byte> w)
    {
        Span<byte> s = w.GetSpan(12);
        BinaryPrimitives.WriteUInt16LittleEndian(s[0..2], CapTypeVirtualChannel);
        BinaryPrimitives.WriteUInt16LittleEndian(s[2..4], 12);
        BinaryPrimitives.WriteUInt32LittleEndian(s[4..8], 0u);    // VCCAPS_NO_COMPR
        BinaryPrimitives.WriteUInt32LittleEndian(s[8..12], 1600u); // VCChunkSize = 1600
        w.Advance(12);
    }

    private static void WriteSurfaceCommandsCapabilitySet(IBufferWriter<byte> w)
    {
        Span<byte> s = w.GetSpan(12);
        BinaryPrimitives.WriteUInt16LittleEndian(s[0..2], CapTypeSurfaceCommands);
        BinaryPrimitives.WriteUInt16LittleEndian(s[2..4], 12);
        // SURFCMDS_SETSURFACEBITS (0x02) | SURFCMDS_FRAMEMARKER (0x10) | SURFCMDS_STREAMSURFACEBITS (0x40)
        BinaryPrimitives.WriteUInt32LittleEndian(s[4..8], 0x00000052u);
        BinaryPrimitives.WriteUInt32LittleEndian(s[8..12], 0u);
        w.Advance(12);
    }

    private static void WriteBitmapCodecsCapabilitySet(IBufferWriter<byte> w)
    {
        // Header (4) + codecCount (1) + NSCodec (19+3=22) + RemoteFX (19+49=68) + ImageRemoteFX (19+49=68) = 163 bytes
        const int totalLen = 4 + 1 + 22 + 68 + 68;
        Span<byte> s = w.GetSpan(totalLen);
        s[..totalLen].Clear();

        BinaryPrimitives.WriteUInt16LittleEndian(s[0..2], CapTypeBitmapCodecs);
        BinaryPrimitives.WriteUInt16LittleEndian(s[2..4], totalLen);
        s[4] = 3; // bitmapCodecCount = 3

        int pos = 5;

        // 1) NSCodec
        CodecGuidNsCodec.CopyTo(s.Slice(pos, 16));
        s[pos + 16] = CodecIdNsCodec;
        BinaryPrimitives.WriteUInt16LittleEndian(s.Slice(pos + 17, 2), 3);
        s[pos + 19] = 1; // fAllowDynamicFidelity
        s[pos + 20] = 1; // fAllowSubsampling
        s[pos + 21] = 3; // colorLossLevel
        pos += 22;

        // 2) RemoteFX (CAVIDEO)
        WriteRfxCodecEntry(s.Slice(pos, 68), CodecGuidRemoteFx, CodecIdRemoteFx);
        pos += 68;

        // 3) Image RemoteFX
        WriteRfxCodecEntry(s.Slice(pos, 68), CodecGuidImageRemoteFx, CodecIdImageRemoteFx);

        w.Advance(totalLen);
    }

    private static void WriteRfxCodecEntry(Span<byte> dest, ReadOnlySpan<byte> guid, byte codecId)
    {
        guid.CopyTo(dest[0..16]);
        dest[16] = codecId;
        BinaryPrimitives.WriteUInt16LittleEndian(dest[17..19], 49); // codecPropertiesLength = 49

        Span<byte> c = dest[19..68];
        BinaryPrimitives.WriteUInt32LittleEndian(c[0..4], 49u);         // length
        BinaryPrimitives.WriteUInt32LittleEndian(c[4..8], 0x00000001u); // CARDP_CAPS_CAPTURE_NON_CAC
        BinaryPrimitives.WriteUInt32LittleEndian(c[8..12], 37u);        // capsLength

        BinaryPrimitives.WriteUInt16LittleEndian(c[12..14], 0xCBC0); // CBY_CAPS
        BinaryPrimitives.WriteUInt32LittleEndian(c[14..18], 8u);
        BinaryPrimitives.WriteUInt16LittleEndian(c[18..20], 1);      // numCapsets = 1

        BinaryPrimitives.WriteUInt16LittleEndian(c[20..22], 0xCBC1); // CBY_CAPSET
        BinaryPrimitives.WriteUInt32LittleEndian(c[22..26], 29u);
        c[26] = 0x01;                                                // codecId = 1
        BinaryPrimitives.WriteUInt16LittleEndian(c[27..29], 0xCFC0); // CLY_CAPSET
        BinaryPrimitives.WriteUInt16LittleEndian(c[29..31], 2);      // numIcaps = 2
        BinaryPrimitives.WriteUInt16LittleEndian(c[31..33], 8);      // icapLen = 8

        // ICAP 0: RLGR1
        BinaryPrimitives.WriteUInt16LittleEndian(c[33..35], 0x0100); // CLW_VERSION_1_0
        BinaryPrimitives.WriteUInt16LittleEndian(c[35..37], 0x0040); // CT_TILE_64x64
        c[37] = 0x00; // flags
        c[38] = 0x01; // CLW_COL_CONV_ICT
        c[39] = 0x01; // CLW_XFORM_DWT_53_A
        c[40] = 0x01; // CLW_ENTROPY_RLGR1

        // ICAP 1: RLGR3
        BinaryPrimitives.WriteUInt16LittleEndian(c[41..43], 0x0100);
        BinaryPrimitives.WriteUInt16LittleEndian(c[43..45], 0x0040);
        c[45] = 0x00;
        c[46] = 0x01;
        c[47] = 0x01;
        c[48] = 0x04; // CLW_ENTROPY_RLGR3
    }

    private static void WriteUInt32Cap(IBufferWriter<byte> w, ushort capType, uint value)
    {
        Span<byte> s = w.GetSpan(8);
        BinaryPrimitives.WriteUInt16LittleEndian(s[0..2], capType);
        BinaryPrimitives.WriteUInt16LittleEndian(s[2..4], 8);
        BinaryPrimitives.WriteUInt32LittleEndian(s[4..8], value);
        w.Advance(8);
    }
}

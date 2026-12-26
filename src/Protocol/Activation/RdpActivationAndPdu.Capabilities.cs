using System.Buffers;
using System.Buffers.Binary;

namespace HvRDP.Protocol;

internal static partial class RdpActivationAndPdu
{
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
        // mandates NEGOTIATEORDERSUPPORT (0x0002) | ZEROBOUNDSDELTASSUPPORT (0x0008) in orderFlags (bytes 34..36).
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

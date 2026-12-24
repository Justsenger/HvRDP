using System.Buffers;
using System.Buffers.Binary;
using HvRDP.Memory;

namespace HvRDP.Protocol;

internal readonly record struct DecodedPointerImage(int Width, int Height, int HotX, int HotY, byte[] BgraPixels);

internal readonly record struct SurfaceBitsCommand(
    int DestLeft,
    int DestTop,
    int DestRight,
    int DestBottom,
    byte BitsPerPixel,
    byte CodecId,
    int Width,
    int Height,
    ReadOnlyMemory<byte> BitmapData);

internal readonly record struct LegacyBitmapRectUpdate(
    int DestLeft,
    int DestTop,
    int DestRight,
    int DestBottom,
    int Width,
    int Height,
    int BitsPerPixel,
    bool IsCompressed,
    bool NoCompressionHeader,
    ReadOnlyMemory<byte> BitmapData);

internal interface IFastPathUpdateSink
{
    void OnPointerHidden();
    void OnPointerDefault();
    void OnPointerPosition(int x, int y);
    void OnPointerShape(DecodedPointerImage image);
    void OnSurfaceFrameMarker(bool isBegin, uint frameId);
    void OnSurfaceBits(in SurfaceBitsCommand command);
    void OnSurfaceBatchEnd() { }
    void OnLegacyBitmapUpdate(ReadOnlySpan<LegacyBitmapRectUpdate> rectangles);
}

/// <summary>
/// Sans-I/O FastPath Input encoder (<c>MS-RDPBCGR §2.2.8.1.2</c>) and FastPath Output / Pointer Cache
/// decoder (<c>MS-RDPBCGR §2.2.9.1.2</c>), including multi-fragment reassembly up to <c>16 MiB</c>
/// and 1/15/16/24/32-bpp XOR+AND mask conversion to BGRA32.
/// </summary>
internal sealed class FastPathCodec
{
    private const byte FastPathInputEventScancode = 0x00;
    private const byte FastPathInputEventMouse = 0x01;
    private const byte FastPathInputEventMouseX = 0x02;
    private const byte FastPathInputEventSync = 0x03;
    private const byte FastPathInputEventUnicode = 0x04;
    private const byte FastPathInputEventRelMouse = 0x05;

    private const byte FastPathKbdRelease = 0x01;
    private const byte FastPathKbdExtended = 0x02;
    private const byte FastPathKbdExtended1 = 0x04;

    private const ushort PtrFlagsWheel = 0x0200;
    private const ushort PtrFlagsHWheel = 0x0400;
    private const ushort PtrFlagsMove = 0x0800;
    private const ushort PtrFlagsDown = 0x8000;
    private const ushort PtrFlagsButton1 = 0x1000; // Left
    private const ushort PtrFlagsButton2 = 0x2000; // Right
    private const ushort PtrFlagsButton3 = 0x4000; // Middle

    private const byte UpdateOrders = 0x00;
    private const byte UpdateBitmap = 0x01;
    private const byte UpdatePalette = 0x02;
    private const byte UpdateSynchronize = 0x03;
    private const byte UpdateSurfCmds = 0x04;
    private const byte UpdatePtrNull = 0x05;
    private const byte UpdatePtrDefault = 0x06;
    private const byte UpdatePtrPosition = 0x08;
    private const byte UpdatePtrColor = 0x09;
    private const byte UpdatePtrCached = 0x0A;
    private const byte UpdatePtrNew = 0x0B;
    private const byte UpdatePtrLarge = 0x0C;

    private const byte FragmentSingle = 0x00;
    private const byte FragmentLast = 0x01;
    private const byte FragmentFirst = 0x02;
    private const byte FragmentNext = 0x03;

    private readonly DecodedPointerImage?[] _pointerCache = new DecodedPointerImage?[256];
    private byte[]? _fragBuffer;
    private int _fragLength;
    private byte _fragUpdateCode;
    private bool _fragActive;

    // Classic 12x19 Windows arrow fallback for SYSPTR_DEFAULT when NativeCursorMode == false.
    private static readonly DecodedPointerImage DefaultSystemArrow = BuildDefaultArrowCursor();

    public void Reset()
    {
        Array.Clear(_pointerCache);
        _fragBuffer = null;
        _fragLength = 0;
        _fragActive = false;
    }

    public static byte[] EncodeInputCommand(in OutboundCommand cmd, IRdpSecurityLayer? securityLayer = null)
    {
        Span<byte> events = stackalloc byte[32];
        byte numEvents;
        int len;

        switch (cmd.Kind)
        {
            case OutboundCommandKind.ScanCode:
            {
                bool ext = cmd.Extended;
                BoundedInputQueue.NormalizeScanCode(cmd.Code, ref ext);
                byte flags = 0;
                if (!cmd.Down)
                    flags |= FastPathKbdRelease;
                if (ext)
                    flags |= FastPathKbdExtended;

                events[0] = (byte)((FastPathInputEventScancode << 5) | flags);
                events[1] = (byte)(cmd.Code & 0xFF);
                numEvents = 1;
                len = 2;
                break;
            }

            case OutboundCommandKind.PauseKey:
            {
                // Pause/Break atomic PC AT sequence: E1 1D 45 (press) followed by E1 9D C5 (release).
                events[0] = (byte)((FastPathInputEventScancode << 5) | FastPathKbdExtended1);
                events[1] = 0x1D;
                events[2] = (byte)(FastPathInputEventScancode << 5);
                events[3] = 0x45;
                events[4] = (byte)((FastPathInputEventScancode << 5) | FastPathKbdExtended1 | FastPathKbdRelease);
                events[5] = 0x1D;
                events[6] = (byte)((FastPathInputEventScancode << 5) | FastPathKbdRelease);
                events[7] = 0x45;
                numEvents = 4;
                len = 8;
                break;
            }

            case OutboundCommandKind.UnicodeKey:
            {
                byte flags = cmd.Down ? (byte)0 : FastPathKbdRelease;
                events[0] = (byte)((FastPathInputEventUnicode << 5) | flags);
                BinaryPrimitives.WriteUInt16LittleEndian(events[1..3], cmd.Code);
                numEvents = 1;
                len = 3;
                break;
            }

            case OutboundCommandKind.KeyboardSync:
            {
                byte toggleFlags = (byte)(cmd.AuxA & 0x0Fu);
                events[0] = (byte)((FastPathInputEventSync << 5) | toggleFlags);
                numEvents = 1;
                len = 1;
                break;
            }

            case OutboundCommandKind.AbsolutePointer:
            case OutboundCommandKind.RelativePointer:
            {
                bool relative = cmd.Kind == OutboundCommandKind.RelativePointer;
                if (!BoundedInputQueue.ValidateRelativePointer(cmd.Button, cmd.Down, cmd.Wheel, 1, 1, cmd.HorizontalWheel))
                    return [];
                bool extended = cmd.Button is HvRdpPointerButton.XButton1 or HvRdpPointerButton.XButton2;
                bool scroll = cmd.Wheel != 0 || cmd.HorizontalWheel != 0;
                byte tag = relative ? FastPathInputEventRelMouse : extended ? FastPathInputEventMouseX : FastPathInputEventMouse;
                ushort x = relative ? unchecked((ushort)cmd.DeltaX) : cmd.X;
                ushort y = relative ? unchecked((ushort)cmd.DeltaY) : cmd.Y;
                // The wheel path returns before applying relative motion.
                bool split = relative && scroll && (x != 0 || y != 0);
                if (split)
                    WritePointer(events, tag, PtrFlagsMove, x, y);
                WritePointer(events[(split ? 7 : 0)..], tag, BuildMousePointerFlags(cmd),
                    split ? (ushort)0 : x, split ? (ushort)0 : y);
                numEvents = (byte)(split ? 2 : 1);
                len = numEvents * 7;
                break;
            }

            default:
                return [];
        }

        return WrapFastPathInputEvents(numEvents, events[..len], securityLayer);
    }

    public static byte[] WrapFastPathInputEvents(byte numEvents, ReadOnlySpan<byte> eventsPayload, IRdpSecurityLayer? securityLayer = null)
    {
        if (securityLayer is { IsEncrypted: true })
            return securityLayer.WrapFastPathInput(numEvents, eventsPayload);

        int totalLen = 2 + eventsPayload.Length;
        if (totalLen <= 0x7F)
        {
            byte[] pdu = new byte[totalLen];
            pdu[0] = (byte)(numEvents << 2);
            pdu[1] = (byte)totalLen;
            eventsPayload.CopyTo(pdu.AsSpan(2));
            return pdu;
        }
        else
        {
            totalLen = 3 + eventsPayload.Length;
            byte[] pdu = new byte[totalLen];
            pdu[0] = (byte)(numEvents << 2);
            BinaryPrimitives.WriteUInt16BigEndian(pdu.AsSpan(1, 2), (ushort)(0x8000 | totalLen));
            eventsPayload.CopyTo(pdu.AsSpan(3));
            return pdu;
        }
    }

    public void ProcessFastPathOutputFrame(
        ReadOnlyMemory<byte> frame,
        int headerLength,
        IRdpSecurityLayer? securityLayer,
        IFastPathUpdateSink sink)
    {
        ReadOnlySpan<byte> span = frame.Span;
        byte encryptionFlags = (byte)((span[0] >> 6) & 0x03);
        ReadOnlyMemory<byte> bodyMem = frame[headerLength..];

        if ((encryptionFlags & 0x02) != 0)
        {
            if (securityLayer is not { IsEncrypted: true })
                throw new HvRdpProtocolException(HvRdpErrorCode.SecurityLayerFailed, "Received encrypted FastPath output without active Standard RDP Security layer.");

            byte[] copy = bodyMem.ToArray();
            ReadOnlySpan<byte> unwrapped = copy;
            if (!securityLayer.TryUnwrapFastPathOutput(encryptionFlags, ref unwrapped))
                throw new HvRdpProtocolException(HvRdpErrorCode.SecurityLayerFailed, "FastPath Standard RDP Security MAC/RC4 verification failed.");

            bodyMem = unwrapped.ToArray();
        }

        int cursor = 0;
        while (bodyMem.Length - cursor >= 3)
        {
            ReadOnlySpan<byte> rem = bodyMem.Span[cursor..];
            byte updateHeader = rem[0];
            byte updateCode = (byte)(updateHeader & 0x0F);
            byte fragmentation = (byte)((updateHeader >> 4) & 0x03);
            byte compression = (byte)((updateHeader >> 6) & 0x03);

            int hdrBytes = 3;
            if (compression == 0x02) // FASTPATH_OUTPUT_COMPRESSION_USED
            {
                if (rem.Length < 4)
                    throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Truncated compressed FastPath update header.");
                byte compFlags = rem[1];
                if ((compFlags & 0x20) != 0)
                    throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Unexpected bulk-compressed FastPath update when MPPC is disabled.");
                hdrBytes = 4;
            }

            ushort size = BinaryPrimitives.ReadUInt16LittleEndian(rem.Slice(hdrBytes - 2, 2));
            if (rem.Length - hdrBytes < size)
                throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, $"FastPath update size {size} exceeds remaining frame bytes {rem.Length - hdrBytes}.");

            ReadOnlyMemory<byte> chunk = bodyMem.Slice(cursor + hdrBytes, size);
            cursor += hdrBytes + size;

            if (fragmentation == FragmentSingle)
            {
                if (_fragActive)
                    throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Received FASTPATH_FRAGMENT_SINGLE while multi-fragment update is active.");
                DispatchUpdate(updateCode, chunk, sink);
            }
            else if (fragmentation == FragmentFirst)
            {
                if (_fragActive)
                    throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Received nested FASTPATH_FRAGMENT_FIRST.");
                _fragActive = true;
                _fragUpdateCode = updateCode;
                _fragLength = 0;
                AppendFragment(chunk.Span);
            }
            else if (fragmentation == FragmentNext)
            {
                if (!_fragActive || _fragUpdateCode != updateCode)
                    throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Received FASTPATH_FRAGMENT_NEXT without matching FIRST.");
                AppendFragment(chunk.Span);
            }
            else // FragmentLast
            {
                if (!_fragActive || _fragUpdateCode != updateCode)
                    throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Received FASTPATH_FRAGMENT_LAST without matching FIRST.");
                AppendFragment(chunk.Span);
                var assembled = _fragBuffer.AsMemory(0, _fragLength);
                _fragActive = false;
                _fragLength = 0;
                DispatchUpdate(updateCode, assembled, sink);
            }
        }
    }

    public void ProcessSlowPathUpdatePayload(ReadOnlyMemory<byte> payload, IFastPathUpdateSink sink)
    {
        ReadOnlySpan<byte> s = payload.Span;
        if (s.Length < 2)
            return;

        ushort updateType = BinaryPrimitives.ReadUInt16LittleEndian(s[0..2]);
        // UPDATE_TYPE_BITMAP = 0x0001
        if (updateType == 0x0001)
            ParseBitmapUpdate(payload, sink);
    }

    private void AppendFragment(ReadOnlySpan<byte> chunk)
    {
        if (chunk.Length > HvRdpLimits.MaxPduBytes - _fragLength)
            throw new HvRdpProtocolException(HvRdpErrorCode.QuotaExceeded, $"Multi-fragment FastPath update exceeds {HvRdpLimits.MaxPduBytes} bytes.");

        int needed = _fragLength + chunk.Length;
        if (_fragBuffer is null || _fragBuffer.Length < needed)
        {
            int newCap = Math.Min(HvRdpLimits.MaxPduBytes, Math.Max(needed, (_fragBuffer?.Length ?? 32768) * 2));
            byte[] next = new byte[newCap];
            if (_fragLength > 0 && _fragBuffer is not null)
                _fragBuffer.AsSpan(0, _fragLength).CopyTo(next);
            _fragBuffer = next;
        }

        chunk.CopyTo(_fragBuffer.AsSpan(_fragLength));
        _fragLength += chunk.Length;
    }

    private void DispatchUpdate(byte updateCode, ReadOnlyMemory<byte> data, IFastPathUpdateSink sink)
    {
        ReadOnlySpan<byte> s = data.Span;
        switch (updateCode)
        {
            case UpdateOrders:
                if (s.Length < 2)
                    throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Truncated FastPath Orders update.");
                ushort numOrders = BinaryPrimitives.ReadUInt16LittleEndian(s[0..2]);
                if (numOrders != 0)
                    throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, $"Server sent {numOrders} unrequested legacy GDI Drawing Orders despite zero-orders negotiation.");
                break;

            case UpdateBitmap:
                if (s.Length < 2)
                    throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Truncated FastPath Bitmap update.");
                ParseBitmapUpdate(data, sink);
                break;

            case UpdatePalette:
            case UpdateSynchronize:
                break;

            case UpdateSurfCmds:
                ParseSurfaceCommands(data, sink);
                sink.OnSurfaceBatchEnd();
                break;

            case UpdatePtrNull:
                sink.OnPointerHidden();
                break;

            case UpdatePtrDefault:
                sink.OnPointerDefault();
                sink.OnPointerShape(DefaultSystemArrow);
                break;

            case UpdatePtrPosition:
                if (s.Length < 4)
                    throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Truncated Pointer Position update.");
                sink.OnPointerPosition(
                    BinaryPrimitives.ReadUInt16LittleEndian(s[0..2]),
                    BinaryPrimitives.ReadUInt16LittleEndian(s[2..4]));
                break;

            case UpdatePtrColor:
                ParseColorOrNewPointer(s, explicitXorBpp: 24, isLarge: false, sink);
                break;

            case UpdatePtrNew:
                if (s.Length < 2)
                    throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Truncated New Pointer update.");
                ushort xorBpp = BinaryPrimitives.ReadUInt16LittleEndian(s[0..2]);
                ParseColorOrNewPointer(s[2..], explicitXorBpp: xorBpp, isLarge: false, sink);
                break;

            case UpdatePtrLarge:
                if (s.Length < 2)
                    throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Truncated Large Pointer update.");
                ushort largeXorBpp = BinaryPrimitives.ReadUInt16LittleEndian(s[0..2]);
                ParseColorOrNewPointer(s[2..], explicitXorBpp: largeXorBpp, isLarge: true, sink);
                break;

            case UpdatePtrCached:
                if (s.Length < 2)
                    throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Truncated Cached Pointer update.");
                ushort cacheIdx = BinaryPrimitives.ReadUInt16LittleEndian(s[0..2]);
                if (cacheIdx < _pointerCache.Length && _pointerCache[cacheIdx] is { } cached)
                    sink.OnPointerShape(cached);
                break;
        }
    }

    private static void ParseSurfaceCommands(ReadOnlyMemory<byte> payload, IFastPathUpdateSink sink)
    {
        int offset = 0;
        while (payload.Length - offset >= 2)
        {
            ReadOnlySpan<byte> s = payload.Span[offset..];
            ushort cmdType = BinaryPrimitives.ReadUInt16LittleEndian(s[0..2]);

            switch (cmdType)
            {
                case 0x0004: // CMDTYPE_FRAME_MARKER (8 bytes)
                {
                    if (s.Length < 8)
                        throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Truncated CMDTYPE_FRAME_MARKER.");
                    ushort frameAction = BinaryPrimitives.ReadUInt16LittleEndian(s[2..4]);
                    uint frameId = BinaryPrimitives.ReadUInt32LittleEndian(s[4..8]);
                    sink.OnSurfaceFrameMarker(isBegin: frameAction == 0x0000, frameId);
                    offset += 8;
                    break;
                }

                case 0x0001: // CMDTYPE_SET_SURFACE_BITS
                case 0x0006: // CMDTYPE_STREAM_SURFACE_BITS
                {
                    // cmdType(2) + destLeft(2) + destTop(2) + destRight(2) + destBottom(2) + TS_BITMAPDATA_EX header (12) = 22 bytes
                    if (s.Length < 22)
                        throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Truncated SurfaceBits command.");

                    ushort left = BinaryPrimitives.ReadUInt16LittleEndian(s[2..4]);
                    ushort top = BinaryPrimitives.ReadUInt16LittleEndian(s[4..6]);
                    ushort right = BinaryPrimitives.ReadUInt16LittleEndian(s[6..8]);
                    ushort bottom = BinaryPrimitives.ReadUInt16LittleEndian(s[8..10]);

                    byte bpp = s[10];
                    byte flags = s[11];
                    // s[12] = reserved
                    byte codecId = s[13];
                    ushort width = BinaryPrimitives.ReadUInt16LittleEndian(s[14..16]);
                    ushort height = BinaryPrimitives.ReadUInt16LittleEndian(s[16..18]);
                    uint bitmapLen = BinaryPrimitives.ReadUInt32LittleEndian(s[18..22]);

                    int extraHdr = 0;
                    if ((flags & 0x01) != 0) // CBR2_HEIGHT_SAME_AS_WIDTH / COMPRESSED_BITMAP_HEADER_EX (24 bytes)
                    {
                        if (s.Length < 46)
                            throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Truncated TS_COMPRESSED_BITMAP_HEADER_EX.");
                        extraHdr = 24;
                    }

                    int headerBytes = 22 + extraHdr;
                    if (bitmapLen > (uint)(s.Length - headerBytes))
                        throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "SurfaceBits bitmapDataLength exceeds PDU bounds.");

                    var cmd = new SurfaceBitsCommand(
                        left,
                        top,
                        right,
                        bottom,
                        bpp,
                        codecId,
                        width,
                        height,
                        payload.Slice(offset + headerBytes, (int)bitmapLen));
                    sink.OnSurfaceBits(in cmd);

                    offset += headerBytes + (int)bitmapLen;
                    break;
                }

                default:
                    throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, $"Unsupported Surface Command type 0x{cmdType:X4}.");
            }
        }
    }

    private static void ParseBitmapUpdate(ReadOnlyMemory<byte> payload, IFastPathUpdateSink sink)
    {
        ReadOnlySpan<byte> s = payload.Span;
        if (s.Length < 4)
            throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Truncated TS_UPDATE_BITMAP_DATA.");

        // updateType(2), numberRectangles(2)
        ushort numRects = BinaryPrimitives.ReadUInt16LittleEndian(s[2..4]);
        if (numRects == 0)
            return;
        if (numRects > 4096)
            throw new HvRdpProtocolException(HvRdpErrorCode.QuotaExceeded, $"TS_UPDATE_BITMAP_DATA rectangle count {numRects} exceeds 4096.");

        var rects = new LegacyBitmapRectUpdate[numRects];
        int offset = 4;
        for (int i = 0; i < numRects; i++)
        {
            if (payload.Length - offset < 18)
                throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Truncated TS_BITMAP_DATA entry.");

            ReadOnlySpan<byte> r = s[offset..];
            ushort left = BinaryPrimitives.ReadUInt16LittleEndian(r[0..2]);
            ushort top = BinaryPrimitives.ReadUInt16LittleEndian(r[2..4]);
            ushort right = BinaryPrimitives.ReadUInt16LittleEndian(r[4..6]);
            ushort bottom = BinaryPrimitives.ReadUInt16LittleEndian(r[6..8]);
            ushort width = BinaryPrimitives.ReadUInt16LittleEndian(r[8..10]);
            ushort height = BinaryPrimitives.ReadUInt16LittleEndian(r[10..12]);
            ushort bpp = BinaryPrimitives.ReadUInt16LittleEndian(r[12..14]);
            ushort flags = BinaryPrimitives.ReadUInt16LittleEndian(r[14..16]);
            ushort bmpLen = BinaryPrimitives.ReadUInt16LittleEndian(r[16..18]);

            bool compressed = (flags & 0x0001) != 0;
            bool noCompHdr = (flags & 0x0400) != 0;
            int hdrSize = 18;

            if (compressed && !noCompHdr)
            {
                if (r.Length < 26)
                    throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Truncated TS_CD_HEADER in TS_BITMAP_DATA.");
                bmpLen = BinaryPrimitives.ReadUInt16LittleEndian(r[20..22]); // cbCompMainBodySize
                hdrSize = 26;
            }

            if (r.Length - hdrSize < bmpLen)
                throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "TS_BITMAP_DATA bitmapDataStream exceeds PDU bounds.");

            // Note: TS_BITMAP_DATA destRight/destBottom are inclusive coordinates on the wire!
            rects[i] = new LegacyBitmapRectUpdate(
                left,
                top,
                right + 1,
                bottom + 1,
                width,
                height,
                bpp,
                compressed,
                noCompHdr,
                payload.Slice(offset + hdrSize, bmpLen));

            offset += hdrSize + bmpLen;
        }

        sink.OnLegacyBitmapUpdate(rects);
    }

    private void ParseColorOrNewPointer(ReadOnlySpan<byte> s, ushort explicitXorBpp, bool isLarge, IFastPathUpdateSink sink)
    {
        int minHeader = isLarge ? 18 : 14;
        if (s.Length < minHeader)
            throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Truncated Pointer attribute header.");

        ushort cacheIndex = BinaryPrimitives.ReadUInt16LittleEndian(s[0..2]);
        ushort hotX = BinaryPrimitives.ReadUInt16LittleEndian(s[2..4]);
        ushort hotY = BinaryPrimitives.ReadUInt16LittleEndian(s[4..6]);
        ushort width = BinaryPrimitives.ReadUInt16LittleEndian(s[6..8]);
        ushort height = BinaryPrimitives.ReadUInt16LittleEndian(s[8..10]);

        uint lenAnd;
        uint lenXor;
        int pos;
        if (isLarge)
        {
            lenAnd = BinaryPrimitives.ReadUInt32LittleEndian(s[10..14]);
            lenXor = BinaryPrimitives.ReadUInt32LittleEndian(s[14..18]);
            pos = 18;
        }
        else
        {
            lenAnd = BinaryPrimitives.ReadUInt16LittleEndian(s[10..12]);
            lenXor = BinaryPrimitives.ReadUInt16LittleEndian(s[12..14]);
            pos = 14;
        }

        if (width == 0 || height == 0 || width > HvRdpLimits.MaxCursorDimension || height > HvRdpLimits.MaxCursorDimension)
            throw new HvRdpProtocolException(HvRdpErrorCode.QuotaExceeded, $"Pointer dimensions {width}x{height} violate [1..{HvRdpLimits.MaxCursorDimension}].");

        if (explicitXorBpp is not (1 or 15 or 16 or 24 or 32))
            throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, $"Unsupported pointer xorBpp {explicitXorBpp}.");

        if ((ulong)lenXor + lenAnd > (ulong)(s.Length - pos))
            throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Pointer XOR/AND masks exceed PDU length.");

        ReadOnlySpan<byte> xorMask = s.Slice(pos, (int)lenXor);
        ReadOnlySpan<byte> andMask = s.Slice(pos + (int)lenXor, (int)lenAnd);

        if (hotX >= width)
            hotX = 0;
        if (hotY >= height)
            hotY = 0;

        byte[] bgra = ConvertPointerMasksToBgra32(width, height, explicitXorBpp, xorMask, andMask);
        var img = new DecodedPointerImage(width, height, hotX, hotY, bgra);

        if (cacheIndex < _pointerCache.Length)
            _pointerCache[cacheIndex] = img;

        sink.OnPointerShape(img);
    }

    internal static byte[] ConvertPointerMasksToBgra32(
        int width,
        int height,
        int xorBpp,
        ReadOnlySpan<byte> xorMask,
        ReadOnlySpan<byte> andMask)
    {
        int andStep = (width + 7) / 8;
        andStep += andStep & 1;

        int xorStep = xorBpp == 1
            ? andStep
            : ((width * ((xorBpp + 7) / 8)) + 1) & ~1;

        if (xorMask.Length < xorStep * height)
            throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Pointer xorMask buffer smaller than required scanlines.");
        if (!andMask.IsEmpty && andMask.Length < andStep * height)
            throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Pointer andMask buffer smaller than required scanlines.");

        byte[] dst = new byte[width * height * 4];
        bool bottomUp = xorBpp != 1;

        bool hasAnyAlpha32 = false;
        if (xorBpp == 32)
        {
            for (int y = 0; y < height && !hasAnyAlpha32; y++)
            {
                ReadOnlySpan<byte> row = xorMask.Slice(y * xorStep, width * 4);
                for (int i = 3; i < row.Length; i += 4)
                {
                    if (row[i] != 0)
                    {
                        hasAnyAlpha32 = true;
                        break;
                    }
                }
            }
        }

        for (int y = 0; y < height; y++)
        {
            int srcY = bottomUp ? (height - 1 - y) : y;
            ReadOnlySpan<byte> xorRow = xorMask.Slice(srcY * xorStep, xorStep);
            ReadOnlySpan<byte> andRow = andMask.IsEmpty ? ReadOnlySpan<byte>.Empty : andMask.Slice(srcY * andStep, andStep);
            Span<byte> dstRow = dst.AsSpan(y * width * 4, width * 4);

            for (int x = 0; x < width; x++)
            {
                bool andBit = !andRow.IsEmpty && ((andRow[x >> 3] & (0x80 >> (x & 7))) != 0);
                byte b, g, r, a;

                if (xorBpp == 1)
                {
                    bool xorBit = (xorRow[x >> 3] & (0x80 >> (x & 7))) != 0;
                    if (!andBit && !xorBit)
                    {
                        b = g = r = 0;
                        a = 255;
                    }
                    else if (!andBit && xorBit)
                    {
                        b = g = r = 255;
                        a = 255;
                    }
                    else if (andBit && !xorBit)
                    {
                        b = g = r = a = 0;
                    }
                    else
                    {
                        byte fill = ((x + y) & 1) != 0 ? (byte)0 : (byte)255;
                        b = g = r = fill;
                        a = 255;
                    }
                }
                else if (xorBpp == 32)
                {
                    int sx = x * 4;
                    b = xorRow[sx];
                    g = xorRow[sx + 1];
                    r = xorRow[sx + 2];
                    byte srcA = xorRow[sx + 3];

                    if (hasAnyAlpha32)
                    {
                        if (andBit && srcA == 0 && r == 255 && g == 255 && b == 255)
                        {
                            byte fill = ((x + y) & 1) != 0 ? (byte)0 : (byte)255;
                            b = g = r = fill;
                            a = 255;
                        }
                        else if (andBit && srcA == 255 && (r | g | b) == 0)
                        {
                            b = g = r = a = 0;
                        }
                        else
                        {
                            a = srcA;
                        }
                    }
                    else
                    {
                        if (!andBit)
                        {
                            a = 255;
                        }
                        else if (r == 255 && g == 255 && b == 255)
                        {
                            byte fill = ((x + y) & 1) != 0 ? (byte)0 : (byte)255;
                            b = g = r = fill;
                            a = 255;
                        }
                        else
                        {
                            b = g = r = a = 0;
                        }
                    }
                }
                else if (xorBpp == 24)
                {
                    int sx = x * 3;
                    b = xorRow[sx];
                    g = xorRow[sx + 1];
                    r = xorRow[sx + 2];

                    if (!andBit)
                    {
                        a = 255;
                    }
                    else if (r == 255 && g == 255 && b == 255)
                    {
                        byte fill = ((x + y) & 1) != 0 ? (byte)0 : (byte)255;
                        b = g = r = fill;
                        a = 255;
                    }
                    else
                    {
                        b = g = r = a = 0;
                    }
                }
                else // 15 / 16 bpp (RGB555 per FreeRDP pointer conversion)
                {
                    ushort px = BinaryPrimitives.ReadUInt16LittleEndian(xorRow.Slice(x * 2, 2));
                    uint r5 = (uint)((px >> 10) & 0x1F);
                    uint g5 = (uint)((px >> 5) & 0x1F);
                    uint b5 = (uint)(px & 0x1F);
                    r = (byte)((r5 << 3) | (r5 >> 2));
                    g = (byte)((g5 << 3) | (g5 >> 2));
                    b = (byte)((b5 << 3) | (b5 >> 2));

                    if (!andBit)
                    {
                        a = 255;
                    }
                    else if (r == 255 && g == 255 && b == 255)
                    {
                        byte fill = ((x + y) & 1) != 0 ? (byte)0 : (byte)255;
                        b = g = r = fill;
                        a = 255;
                    }
                    else
                    {
                        b = g = r = a = 0;
                    }
                }

                int dx = x * 4;
                dstRow[dx] = b;
                dstRow[dx + 1] = g;
                dstRow[dx + 2] = r;
                dstRow[dx + 3] = a;
            }
        }

        return dst;
    }

    private static void WritePointer(Span<byte> dst, byte tag, ushort flags, ushort x, ushort y)
    {
        dst[0] = (byte)(tag << 5);
        BinaryPrimitives.WriteUInt16LittleEndian(dst[1..], flags);
        BinaryPrimitives.WriteUInt16LittleEndian(dst[3..], x);
        BinaryPrimitives.WriteUInt16LittleEndian(dst[5..], y);
    }

    private static ushort BuildMousePointerFlags(in OutboundCommand cmd)
    {
        if (cmd.Wheel != 0) return (ushort)(PtrFlagsWheel | (cmd.Wheel & 0x1ff));
        if (cmd.HorizontalWheel != 0) return (ushort)(PtrFlagsHWheel | (cmd.HorizontalWheel & 0x1ff));
        int button = cmd.Button switch
        {
            HvRdpPointerButton.Left => PtrFlagsButton1,
            HvRdpPointerButton.Right => PtrFlagsButton2,
            HvRdpPointerButton.Middle => PtrFlagsButton3,
            HvRdpPointerButton.XButton1 => 1,
            HvRdpPointerButton.XButton2 => 2,
            _ => PtrFlagsMove,
        };
        return (ushort)(button | (cmd.Down ? PtrFlagsDown : 0));
    }

    private static DecodedPointerImage BuildDefaultArrowCursor()
    {
        string[] rows =
        [
            "X...........",
            "XX..........",
            "XOX.........",
            "XOOX........",
            "XOOOX.......",
            "XOOOOX......",
            "XOOOOOX.....",
            "XOOOOOOX....",
            "XOOOOOOOX...",
            "XOOOOOOOOX..",
            "XOOOOOXXXXX.",
            "XOOXOOX.....",
            "XOX.XOOX....",
            "XX..XOOX....",
            "X....XOOX...",
            ".....XOOX...",
            "......XX....",
        ];

        int h = rows.Length;
        int w = rows[0].Length;
        byte[] px = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                char c = rows[y][x];
                int idx = (y * w + x) * 4;
                if (c == 'X')
                {
                    px[idx + 3] = 255;
                }
                else if (c == 'O')
                {
                    px[idx] = 255;
                    px[idx + 1] = 255;
                    px[idx + 2] = 255;
                    px[idx + 3] = 255;
                }
            }
        }
        return new DecodedPointerImage(w, h, 0, 0, px);
    }
}

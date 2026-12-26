using System.Buffers.Binary;

namespace HvRDP.Protocol;

internal sealed partial class FastPathCodec
{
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
                sink.OnPointerShape(s_defaultSystemArrow);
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
}

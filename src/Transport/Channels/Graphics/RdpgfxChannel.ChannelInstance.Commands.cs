using System.Buffers.Binary;
using HvRDP.Graphics;

namespace HvRDP.Channels;

internal sealed partial class RdpgfxChannel
{
    internal sealed partial class ChannelInstance
    {
        // Keep the first unrecognized byte for channel diagnostics without assigning meaning to its bits.
        internal byte? FirstUnknownHevcFrameAttributes { get; private set; }

        private void HandleWireToSurface1(ReadOnlySpan<byte> body)
        {
            if (body.Length < 17)
                throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Truncated RDPGFX_WIRE_TO_SURFACE_PDU_1.");

            ushort surfaceId = BinaryPrimitives.ReadUInt16LittleEndian(body[0..2]);
            ushort codecId = BinaryPrimitives.ReadUInt16LittleEndian(body[2..4]);
            byte pf = body[4];
            if (pf is not ((byte)GfxSurfacePixelFormat.Xrgb8888 or (byte)GfxSurfacePixelFormat.Argb8888))
                throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, $"Invalid WireToSurface1 pixelFormat 0x{pf:X2}.");

            bool allowEmptyRect = codecId is RdpgfxCodecIds.Avc420 or RdpgfxCodecIds.Avc444 or RdpgfxCodecIds.Avc444V2 or RdpgfxCodecIds.Hevc420;
            HvRdpRect destRect = ReadRect16(body[5..13], allowEmptyRect);

            uint bitmapDataLength = BinaryPrimitives.ReadUInt32LittleEndian(body[13..17]);
            if (bitmapDataLength > (uint)(body.Length - 17))
                throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "WireToSurface1 bitmapDataLength exceeds PDU.");

            EnsureCodecAllowed(codecId);
            ReadOnlySpan<byte> payload = body.Slice(17, (int)bitmapDataLength);

            switch (codecId)
            {
                case RdpgfxCodecIds.Uncompressed:
                    _owner._pipeline.WireToSurfaceUncompressed(surfaceId, (GfxSurfacePixelFormat)pf, destRect, payload);
                    break;

                case RdpgfxCodecIds.Avc420:
                {
                    HvRdpRect[] rects = ReadH264Metablock(ref payload);
                    if (!payload.IsEmpty)
                        _owner._pipeline.WireToSurfaceAvc420(surfaceId, rects, payload);
                    break;
                }

                case RdpgfxCodecIds.Avc444:
                case RdpgfxCodecIds.Avc444V2:
                {
                    ParseAvc444Stream(
                        payload,
                        out byte lc,
                        out HvRdpRect[] rects0,
                        out ReadOnlySpan<byte> stream0,
                        out HvRdpRect[] rects1,
                        out ReadOnlySpan<byte> stream1);
                    if (stream0.IsEmpty && stream1.IsEmpty)
                        break;

                    // Keep LC=3 and the original slots even when only one block has video.
                    _owner._pipeline.WireToSurfaceAvc444(
                        surfaceId,
                        isV2: codecId == RdpgfxCodecIds.Avc444V2,
                        lc,
                        rects0,
                        stream0,
                        rects1,
                        stream1);
                    break;
                }

                case RdpgfxCodecIds.Hevc420:
                {
                    ParseHevc420Stream(payload, _confirmedVersion, out HvRdpRect[] rects, out ReadOnlySpan<byte> annexB,
                        out ReadOnlySpan<byte> nalLengths, out bool hasFrameAttributes, out byte frameAttributes);
                    if (hasFrameAttributes && frameAttributes > 1)
                        FirstUnknownHevcFrameAttributes ??= frameAttributes;

                    if (!annexB.IsEmpty)
                        _owner._pipeline.WireToSurfaceHevc420(surfaceId, rects, annexB, nalLengths, hasFrameAttributes, frameAttributes);
                    break;
                }

                case RdpgfxCodecIds.NsCodec:
                case RdpgfxCodecIds.ClearCodec:
                case RdpgfxCodecIds.CaProgressive:
                case RdpgfxCodecIds.CaProgressiveV2:
                case RdpgfxCodecIds.Planar:
                case RdpgfxCodecIds.CaVideo:
                    _owner._pipeline.WireToSurfaceSoftwareCodec(surfaceId, codecId, (GfxSurfacePixelFormat)pf, destRect, payload);
                    break;

                case RdpgfxCodecIds.Alpha:
                    return;
                default:
                    return;
            }
        }

        private void HandleWireToSurface2(ReadOnlySpan<byte> body)
        {
            if (body.Length < 13)
                throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Truncated RDPGFX_WIRE_TO_SURFACE_PDU_2.");

            ushort surfaceId = BinaryPrimitives.ReadUInt16LittleEndian(body[0..2]);
            ushort codecId = BinaryPrimitives.ReadUInt16LittleEndian(body[2..4]);
            byte pf = body[8];
            uint bitmapDataLength = BinaryPrimitives.ReadUInt32LittleEndian(body[9..13]);

            if (pf is not ((byte)GfxSurfacePixelFormat.Xrgb8888 or (byte)GfxSurfacePixelFormat.Argb8888))
                throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, $"Invalid WireToSurface2 pixelFormat 0x{pf:X2}.");
            if (codecId is not (RdpgfxCodecIds.CaProgressive or RdpgfxCodecIds.CaProgressiveV2))
                throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, $"Invalid WireToSurface2 codecId 0x{codecId:X4}.");
            if (bitmapDataLength > (uint)(body.Length - 13))
                throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "WireToSurface2 bitmapDataLength exceeds PDU.");

            EnsureCodecAllowed(codecId);
            ReadOnlySpan<byte> payload = body.Slice(13, (int)bitmapDataLength);
            _owner._pipeline.WireToSurfaceSoftwareCodec(surfaceId, codecId, (GfxSurfacePixelFormat)pf, new HvRdpRect(0, 0, 0, 0), payload, BinaryPrimitives.ReadUInt32LittleEndian(body[4..]));
        }

        private void HandleSolidFill(ReadOnlySpan<byte> body)
        {
            if (body.Length < 8)
                throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Truncated RDPGFX_SOLID_FILL_PDU.");

            ushort surfaceId = BinaryPrimitives.ReadUInt16LittleEndian(body[0..2]);
            byte b = body[2];
            byte g = body[3];
            byte r = body[4];
            ushort rectCount = BinaryPrimitives.ReadUInt16LittleEndian(body[6..8]);

            if (body.Length < 8 + rectCount * 8)
                throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Truncated fillRects in RDPGFX_SOLID_FILL_PDU.");

            HvRdpRect[] rects = new HvRdpRect[rectCount];
            int pos = 8;
            for (int i = 0; i < rectCount; i++)
            {
                rects[i] = ReadRect16(body.Slice(pos, 8), allowEmpty: false);
                pos += 8;
            }

            _owner._pipeline.SolidFill(surfaceId, b, g, r, rects);
        }

        private void HandleSurfaceToSurface(ReadOnlySpan<byte> body)
        {
            if (body.Length < 14)
                throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Truncated RDPGFX_SURFACE_TO_SURFACE_PDU.");

            ushort srcId = BinaryPrimitives.ReadUInt16LittleEndian(body[0..2]);
            ushort dstId = BinaryPrimitives.ReadUInt16LittleEndian(body[2..4]);
            HvRdpRect srcRect = ReadRect16(body[4..12], allowEmpty: false);
            ushort ptCount = BinaryPrimitives.ReadUInt16LittleEndian(body[12..14]);

            if (body.Length < 14 + ptCount * 4)
                throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Truncated destPts in RDPGFX_SURFACE_TO_SURFACE_PDU.");

            (int X, int Y)[] pts = new (int X, int Y)[ptCount];
            int pos = 14;
            for (int i = 0; i < ptCount; i++)
            {
                pts[i] = (
                    BinaryPrimitives.ReadUInt16LittleEndian(body.Slice(pos, 2)),
                    BinaryPrimitives.ReadUInt16LittleEndian(body.Slice(pos + 2, 2)));
                pos += 4;
            }

            _owner._pipeline.SurfaceToSurface(srcId, dstId, srcRect, pts);
        }

        private void HandleSurfaceToCache(ReadOnlySpan<byte> body)
        {
            if (body.Length < 20)
                throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Truncated RDPGFX_SURFACE_TO_CACHE_PDU.");

            ushort surfaceId = BinaryPrimitives.ReadUInt16LittleEndian(body[0..2]);
            ulong cacheKey = BinaryPrimitives.ReadUInt64LittleEndian(body[2..10]);
            ushort cacheSlot = BinaryPrimitives.ReadUInt16LittleEndian(body[10..12]);
            HvRdpRect srcRect = ReadRect16(body[12..20], allowEmpty: false);

            if (!_owner._pipeline.SurfaceToCache(surfaceId, cacheKey, cacheSlot, srcRect))
                throw new HvRdpProtocolException(HvRdpErrorCode.QuotaExceeded, $"SurfaceToCache(slot={cacheSlot}) exceeded bitmap cache quota.");
        }

        private void HandleCacheToSurface(ReadOnlySpan<byte> body)
        {
            if (body.Length < 6)
                throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Truncated RDPGFX_CACHE_TO_SURFACE_PDU.");

            ushort cacheSlot = BinaryPrimitives.ReadUInt16LittleEndian(body[0..2]);
            ushort surfaceId = BinaryPrimitives.ReadUInt16LittleEndian(body[2..4]);
            ushort ptCount = BinaryPrimitives.ReadUInt16LittleEndian(body[4..6]);

            if (body.Length < 6 + ptCount * 4)
                throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Truncated destPts in RDPGFX_CACHE_TO_SURFACE_PDU.");

            (int X, int Y)[] pts = new (int X, int Y)[ptCount];
            int pos = 6;
            for (int i = 0; i < ptCount; i++)
            {
                pts[i] = (
                    BinaryPrimitives.ReadUInt16LittleEndian(body.Slice(pos, 2)),
                    BinaryPrimitives.ReadUInt16LittleEndian(body.Slice(pos + 2, 2)));
                pos += 4;
            }

            _owner._pipeline.CacheToSurface(cacheSlot, surfaceId, pts);
        }

        private static void HandleCacheImportReply(ReadOnlySpan<byte> body)
        {
            if (body.Length < 2)
                throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Truncated RDPGFX_CACHE_IMPORT_REPLY_PDU.");

            ushort count = BinaryPrimitives.ReadUInt16LittleEndian(body[0..2]);
            if (count > MaxCacheImportEntries || body.Length < 2 + count * 2)
                throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Invalid importedEntriesCount in RDPGFX_CACHE_IMPORT_REPLY_PDU.");
        }

        private void HandleMapSurfaceToOutput(ReadOnlySpan<byte> body)
        {
            if (body.Length < 12)
                throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Truncated RDPGFX_MAP_SURFACE_TO_OUTPUT_PDU.");

            ushort surfaceId = BinaryPrimitives.ReadUInt16LittleEndian(body[0..2]);
            uint originX = BinaryPrimitives.ReadUInt32LittleEndian(body[4..8]);
            uint originY = BinaryPrimitives.ReadUInt32LittleEndian(body[8..12]);

            if (originX > HvRdpLimits.MaxSurfaceDimension || originY > HvRdpLimits.MaxSurfaceDimension)
                throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "MapSurfaceToOutput origin exceeds maximum surface size.");

            _owner._pipeline.MapSurfaceToOutput(surfaceId, (int)originX, (int)originY, (ulong)Environment.TickCount64);
        }

        private void HandleMapSurfaceToScaledOutput(ReadOnlySpan<byte> body)
        {
            if (body.Length < 20)
                throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Truncated RDPGFX_MAP_SURFACE_TO_SCALED_OUTPUT_PDU.");

            ushort surfaceId = BinaryPrimitives.ReadUInt16LittleEndian(body[0..2]);
            uint originX = BinaryPrimitives.ReadUInt32LittleEndian(body[4..8]);
            uint originY = BinaryPrimitives.ReadUInt32LittleEndian(body[8..12]);
            uint targetW = BinaryPrimitives.ReadUInt32LittleEndian(body[12..16]);
            uint targetH = BinaryPrimitives.ReadUInt32LittleEndian(body[16..20]);

            if (originX > HvRdpLimits.MaxSurfaceDimension || originY > HvRdpLimits.MaxSurfaceDimension ||
                targetW == 0 || targetH == 0 || (ulong)targetW * targetH > HvRdpLimits.MaxFrameBufferBytes / 4 ||
                targetW > HvRdpLimits.MaxSurfaceDimension || targetH > HvRdpLimits.MaxSurfaceDimension)
            {
                throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "MapSurfaceToScaledOutput bounds exceed maximum surface size.");
            }

            _owner._pipeline.MapSurfaceToScaledOutput(surfaceId, (int)originX, (int)originY,
                (int)targetW, (int)targetH, (ulong)Environment.TickCount64);
        }

        private void HandleWindowMapping(ReadOnlySpan<byte> body, bool scaled)
        {
            if (body.Length < (scaled ? 26 : 18))
                throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Truncated graphics window mapping.");

            ushort id = BinaryPrimitives.ReadUInt16LittleEndian(body);
            ulong window = BinaryPrimitives.ReadUInt64LittleEndian(body[2..]);
            uint mappedW = BinaryPrimitives.ReadUInt32LittleEndian(body[10..]);
            uint mappedH = BinaryPrimitives.ReadUInt32LittleEndian(body[14..]);
            uint targetW = scaled ? BinaryPrimitives.ReadUInt32LittleEndian(body[18..]) : mappedW;
            uint targetH = scaled ? BinaryPrimitives.ReadUInt32LittleEndian(body[22..]) : mappedH;
            if (mappedW == 0 || mappedH == 0 || targetW == 0 || targetH == 0 ||
                mappedW > HvRdpLimits.MaxSurfaceDimension || mappedH > HvRdpLimits.MaxSurfaceDimension ||
                targetW > HvRdpLimits.MaxSurfaceDimension || targetH > HvRdpLimits.MaxSurfaceDimension ||
                (ulong)targetW * targetH > HvRdpLimits.MaxFrameBufferBytes / 4)
                throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Invalid graphics window dimensions.");

            _owner._pipeline.MapSurfaceToScaledWindow(id, window, (int)mappedW, (int)mappedH,
                (int)targetW, (int)targetH, (ulong)Environment.TickCount64);
        }

        private void EnsureCodecAllowed(ushort codecId)
        {
            if (codecId >= _allowedCodecs.Length || !_allowedCodecs[codecId])
                throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, $"RDPGFX codecId 0x{codecId:X4} is not allowed under negotiated caps 0x{_confirmedVersion:X8} (flags=0x{_confirmedFlags:X8}).");
        }

        private static HvRdpRect ReadRect16(ReadOnlySpan<byte> s, bool allowEmpty)
        {
            ushort l = BinaryPrimitives.ReadUInt16LittleEndian(s[0..2]);
            ushort t = BinaryPrimitives.ReadUInt16LittleEndian(s[2..4]);
            ushort r = BinaryPrimitives.ReadUInt16LittleEndian(s[4..6]);
            ushort b = BinaryPrimitives.ReadUInt16LittleEndian(s[6..8]);

            if (allowEmpty)
            {
                if (r < l || b < t)
                    throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, $"Inverted RDPGFX RECTANGLE_16 [{l},{t},{r},{b}].");
            }
            else
            {
                if (r <= l || b <= t)
                    throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, $"Empty or inverted RDPGFX RECTANGLE_16 [{l},{t},{r},{b}].");
            }

            return new HvRdpRect(l, t, r, b);
        }

        internal static HvRdpRect[] ReadH264Metablock(ref ReadOnlySpan<byte> span)
        {
            if (span.Length < 4)
                throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Truncated RDPGFX_H264_METABLOCK.");

            uint numRects = BinaryPrimitives.ReadUInt32LittleEndian(span[0..4]);
            if (numRects > MaxMetaRegionCount)
                throw new HvRdpProtocolException(HvRdpErrorCode.QuotaExceeded, $"RDPGFX_H264_METABLOCK numRegionRects {numRects} exceeds {MaxMetaRegionCount}.");

            long metaBytes = 4L + (long)numRects * 10L; // 8 bytes RECTANGLE_16 + 2 bytes QUANT_QUALITY
            if (span.Length < metaBytes)
                throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Truncated regionRects/quantQualityVals in RDPGFX_H264_METABLOCK.");

            HvRdpRect[] rects = new HvRdpRect[numRects];
            int pos = 4;
            for (int i = 0; i < (int)numRects; i++)
            {
                rects[i] = ReadRect16(span.Slice(pos, 8), allowEmpty: false);
                pos += 8;
            }

            // Advance past quantQualityVals (2 bytes * numRects)
            span = span[(int)metaBytes..];
            return rects;
        }

        internal static void ParseAvc444Stream(
            ReadOnlySpan<byte> payload,
            out byte lc,
            out HvRdpRect[] rects0,
            out ReadOnlySpan<byte> stream0,
            out HvRdpRect[] rects1,
            out ReadOnlySpan<byte> stream1)
            => ParseAvc444Stream(payload, out lc, out _, out rects0, out stream0, out rects1, out stream1);

        internal static void ParseAvc444Stream(
            ReadOnlySpan<byte> payload,
            out byte lc,
            out bool fixedQuality,
            out HvRdpRect[] rects0,
            out ReadOnlySpan<byte> stream0,
            out HvRdpRect[] rects1,
            out ReadOnlySpan<byte> stream1)
        {
            if (payload.Length < 4)
                throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Truncated RDPGFX_AVC444_BITMAP_STREAM header.");

            uint header = BinaryPrimitives.ReadUInt32LittleEndian(payload);
            uint cbBitstream1 = header & 0x3FFFFFFFu;
            lc = (byte)(header >> 30);
            fixedQuality = lc == 3;
            ReadOnlySpan<byte> blocks = payload[4..];
            if (cbBitstream1 > (uint)blocks.Length ||
                (lc == 1 && cbBitstream1 != (uint)blocks.Length) ||
                (lc == 2 && cbBitstream1 != 0))
            {
                throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation,
                    $"Invalid AVC444 cbAvc420EncodedBitstream1 {cbBitstream1} for LC={lc} and {blocks.Length} bytes.");
            }

            // Bound each block before reading its metadata. LC=2 carries only auxiliary data in slot 0.
            bool dual = lc == 0 || fixedQuality;
            stream0 = dual ? blocks[..(int)cbBitstream1] : blocks;
            rects0 = ReadH264Metablock(ref stream0);
            if (dual)
            {
                stream1 = blocks[(int)cbBitstream1..];
                rects1 = ReadH264Metablock(ref stream1);
                return;
            }

            rects1 = [];
            stream1 = default;
        }

        internal static void ParseHevc420Stream(
            ReadOnlySpan<byte> payload,
            uint negotiatedVersion,
            out HvRdpRect[] rects,
            out ReadOnlySpan<byte> annexB)
            => ParseHevc420Stream(payload, negotiatedVersion, out rects, out annexB, out _, out _, out _);

        internal static void ParseHevc420Stream(
            ReadOnlySpan<byte> payload,
            uint negotiatedVersion,
            out HvRdpRect[] rects,
            out ReadOnlySpan<byte> annexB,
            out ReadOnlySpan<byte> nalLengths,
            out bool hasFrameAttributes,
            out byte frameAttributes)
        {
            ReadOnlySpan<byte> cursor = payload;
            rects = ReadH264Metablock(ref cursor);

            if (cursor.Length < 4)
                throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Truncated HEVC420 cbNalSizes.");

            uint cbNalSizes = BinaryPrimitives.ReadUInt32LittleEndian(cursor[0..4]);
            if (cbNalSizes == 0 || cbNalSizes > 2048 || (cbNalSizes & 3u) != 0 || cursor.Length < 4 + (int)cbNalSizes)
                throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, $"Invalid HEVC420 NAL size table length {cbNalSizes}.");

            nalLengths = cursor.Slice(4, (int)cbNalSizes);
            long sumNalBytes = 0;
            for (int pos = 0; pos < nalLengths.Length; pos += 4)
                sumNalBytes += BinaryPrimitives.ReadUInt32LittleEndian(nalLengths[pos..]);

            cursor = cursor[(4 + nalLengths.Length)..];
            hasFrameAttributes = negotiatedVersion is RdpgfxCapVersions.V113 or RdpgfxCapVersions.V115;
            frameAttributes = 0;
            if (hasFrameAttributes)
            {
                if (cursor.Length < 1)
                    throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Missing HEVC420 frameAttributes byte on RDPGFX 11.3/11.5.");
                frameAttributes = cursor[0];
                cursor = cursor[1..];
            }

            if (sumNalBytes != cursor.Length)
                throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, $"HEVC420 NAL table sum ({sumNalBytes}) mismatches Annex-B payload ({cursor.Length}).");

            annexB = cursor;
        }
    }
}

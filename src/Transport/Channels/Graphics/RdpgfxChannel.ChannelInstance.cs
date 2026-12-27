using System.Buffers.Binary;
using HvRDP.Graphics;

namespace HvRDP.Channels;

internal sealed partial class RdpgfxChannel
{
    internal sealed partial class ChannelInstance : IDynamicChannelInstance
    {
        private readonly RdpgfxChannel _owner;
        private readonly Action<ReadOnlySpan<byte>> _send;
        private readonly ZgfxDecompressor _zgfx = new();
        private readonly bool[] _allowedCodecs = new bool[0x0013];

        private List<AdvertisedCapSet> _lastAdvertised = [];
        private bool _capsConfirmed;
        private uint _confirmedVersion;
        private uint _confirmedFlags;
        private ulong _frameStartTickMs;

        public ChannelInstance(RdpgfxChannel owner, Action<ReadOnlySpan<byte>> send)
        {
            _owner = owner;
            _send = send;
        }

        private readonly object _negotiation = new();
        public void OnOpen()
        {
            lock (_negotiation)
            {
                Volatile.Write(ref _owner._active, this);
                AdvertiseCapabilities(reset: false);
            }
        }

        public void OnClose()
        {
            lock (_negotiation)
            {
                if (Interlocked.CompareExchange(ref _owner._active, null, this) == this)
                    _owner._pipeline.DropAllSurfacesAndCache();
                ClearNegotiation();
            }
        }

        public void OnDataReceived(ReadOnlySpan<byte> completePdu)
        {
            if (!_zgfx.TryDecompress(completePdu, out ReadOnlySpan<byte> stream) || stream.IsEmpty)
                throw new HvRdpProtocolException(HvRdpErrorCode.CodecError, "rdpgfx ZGFX bulk decompression failed.");

            lock (_negotiation) ProcessDecompressedStream(stream);
        }

        internal void ProcessDecompressedStream(ReadOnlySpan<byte> stream)
        {
            int offset = 0;
            while (offset < stream.Length)
            {
                if (stream.Length - offset < RdpgfxHeaderSize)
                    throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Truncated RDPGFX_HEADER.");

                ushort cmdId = BinaryPrimitives.ReadUInt16LittleEndian(stream.Slice(offset, 2));
                uint pduLength = BinaryPrimitives.ReadUInt32LittleEndian(stream.Slice(offset + 4, 4));
                if (pduLength < RdpgfxHeaderSize || pduLength > (uint)(stream.Length - offset))
                    throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, $"Invalid RDPGFX_HEADER pduLength {pduLength} for cmdId 0x{cmdId:X4}.");

                ReadOnlySpan<byte> fullPdu = stream.Slice(offset, (int)pduLength);
                ReadOnlySpan<byte> body = fullPdu[RdpgfxHeaderSize..];
                offset += (int)pduLength;

                if (!_capsConfirmed && cmdId is not (CmdCapsConfirm or CmdCapsReset or CmdUnused0014))
                    continue;

                DispatchPdu(cmdId, fullPdu.Length, body);
            }
        }

        private void ClearNegotiation()
        {
            _capsConfirmed = false;
            _confirmedVersion = _confirmedFlags = 0;
            _frameStartTickMs = 0;
            Array.Clear(_allowedCodecs);
            _lastAdvertised = [];
        }

        private void AdvertiseCapabilities(bool reset)
        {
            ClearNegotiation();
            _owner._pipeline.DropAllSurfacesAndCache();
            if (reset) _owner._onCapsUpdated(0u, false);

            // Only this instance owns the generated list. Replace it as a unit before
            // sending, since a synchronous callback can already deliver the confirmation.
            byte[] pdu = _owner.BuildCapsAdvertisePdu(out var advertised);
            _lastAdvertised = advertised;
            _send(pdu);
        }

        private void DispatchPdu(ushort cmdId, int fullPduLength, ReadOnlySpan<byte> body)
        {
            switch (cmdId)
            {
                case CmdCapsConfirm:
                    HandleCapsConfirm(body);
                    break;

                case CmdCapsReset:
                    AdvertiseCapabilities(reset: true);
                    break;

                case CmdResetGraphics:
                    HandleResetGraphics(fullPduLength, body);
                    break;

                case CmdCreateSurface:
                    HandleCreateSurface(body);
                    break;

                case CmdDeleteSurface:
                    if (body.Length < 2)
                        throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Truncated RDPGFX_DELETE_SURFACE_PDU.");
                    ushort deleted = BinaryPrimitives.ReadUInt16LittleEndian(body[0..2]);
                    _owner._pipeline.DeleteSurface(deleted);
                    break;

                case CmdStartFrame:
                    if (body.Length < 8)
                        throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Truncated RDPGFX_START_FRAME_PDU.");
                    _frameStartTickMs = (ulong)Environment.TickCount64;
                    _owner._pipeline.StartFrame(
                        timestamp: BinaryPrimitives.ReadUInt32LittleEndian(body[0..4]),
                        frameId: BinaryPrimitives.ReadUInt32LittleEndian(body[4..8]));
                    break;

                case CmdEndFrame:
                    HandleEndFrame(body);
                    break;

                case CmdWireToSurface1:
                    HandleWireToSurface1(body);
                    break;

                case CmdWireToSurface2:
                    HandleWireToSurface2(body);
                    break;

                case CmdDeleteEncodingContext:
                    if (body.Length < 6)
                        throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Truncated RDPGFX_DELETE_ENCODING_CONTEXT_PDU.");
                    _owner._pipeline.DeleteEncodingContext(BinaryPrimitives.ReadUInt16LittleEndian(body), BinaryPrimitives.ReadUInt32LittleEndian(body[2..]));
                    break;

                case CmdSolidFill:
                    HandleSolidFill(body);
                    break;

                case CmdSurfaceToSurface:
                    HandleSurfaceToSurface(body);
                    break;

                case CmdSurfaceToCache:
                    HandleSurfaceToCache(body);
                    break;

                case CmdCacheToSurface:
                    HandleCacheToSurface(body);
                    break;

                case CmdEvictCacheEntry:
                    if (body.Length < 2)
                        throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Truncated RDPGFX_EVICT_CACHE_ENTRY_PDU.");
                    _owner._pipeline.EvictCacheEntry(BinaryPrimitives.ReadUInt16LittleEndian(body[0..2]));
                    break;

                case CmdCacheImportReply:
                    HandleCacheImportReply(body);
                    break;

                case CmdMapSurfaceToOutput:
                    HandleMapSurfaceToOutput(body);
                    break;

                case CmdMapSurfaceToScaledOutput:
                    HandleMapSurfaceToScaledOutput(body);
                    break;

                case CmdMapSurfaceToWindow:
                    HandleWindowMapping(body, scaled: false);
                    break;

                case CmdMapSurfaceToScaledWindow:
                    HandleWindowMapping(body, scaled: true);
                    break;

                case CmdUnused0014:
                case CmdProtectSurface:
                case CmdWatermark:
                    break;

                default:
                    throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, $"Unsupported RDPGFX cmdId 0x{cmdId:X4}.");
            }
        }

        private void HandleCapsConfirm(ReadOnlySpan<byte> body)
        {
            if (body.Length < 8)
                throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Truncated RDPGFX_CAPS_CONFIRM_PDU.");

            uint version = BinaryPrimitives.ReadUInt32LittleEndian(body[0..4]);
            uint dataLen = BinaryPrimitives.ReadUInt32LittleEndian(body[4..8]);
            if (dataLen != (uint)(body.Length - 8))
                throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "RDPGFX_CAPS_CONFIRM_PDU capsDataLength mismatch.");

            AdvertisedCapSet? matched = null;
            for (int i = 0; i < _lastAdvertised.Count; i++)
            {
                if (_lastAdvertised[i].Version == version)
                {
                    matched = _lastAdvertised[i];
                    break;
                }
            }

            if (matched is null)
                throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, $"Server confirmed unadvertised RDPGFX version 0x{version:X8}.");

            if (dataLen < matched.Value.DataLength)
                throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, $"Truncated capability data for version 0x{version:X8}.");

            uint flags = BinaryPrimitives.ReadUInt32LittleEndian(body[8..12]);
            uint mandatoryMask = matched.Value.Flags & (RdpgfxCapsFlags.SmallCache | RdpgfxCapsFlags.AvcThinClient);
            if (mandatoryMask != 0 && (flags & (RdpgfxCapsFlags.SmallCache | RdpgfxCapsFlags.AvcThinClient)) != mandatoryMask)
                throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, $"Server failed to confirm mandatory RDPGFX flags 0x{mandatoryMask:X8} on version 0x{version:X8}.");

            // A peer can confirm before its restarted encoder has exited the old profile.
            bool avc = AllowsAvc(matched.Value, flags);

            bool hevc = version >= RdpgfxCapVersions.V112 &&
                (flags & matched.Value.Flags & RdpgfxCapsFlags.HevcEnable) != 0;
            Span<bool> allowed = stackalloc bool[_allowedCodecs.Length];
            allowed.Fill(true);
            allowed[RdpgfxCodecIds.Avc420] = avc;
            allowed[RdpgfxCodecIds.Avc444] = avc && version >= RdpgfxCapVersions.V100;
            allowed[RdpgfxCodecIds.Avc444V2] = avc && version >= RdpgfxCapVersions.V103;
            allowed[RdpgfxCodecIds.Hevc420] = hevc;

            // Commit only after validation. Keep the peer's flags for diagnostics,
            // but never let its HEVC bit expand the local offer.
            _owner._pipeline.SetConfirmedCaps(version, hevc ? flags : flags & ~RdpgfxCapsFlags.HevcEnable);
            allowed.CopyTo(_allowedCodecs);
            _confirmedVersion = version;
            _confirmedFlags = flags;
            _capsConfirmed = true;
            IHvRdpDiagnosticSink.Report(
                _owner._diagnostics,
                HvRdpDiagnosticKind.GfxCapabilitiesConfirmed,
                HvRdpDiagnosticSeverity.Information,
                state: version,
                value: flags);
            _owner._onCapsUpdated(version, true);
        }

        internal static bool AllowsAvc(AdvertisedCapSet local, uint confirmed) => local.Version switch
        {
            RdpgfxCapVersions.V81 => (local.Flags & confirmed & RdpgfxCapsFlags.Avc420Enabled) != 0,
            RdpgfxCapVersions.V101 => true, // Offered only with working H.264. No disable flag in this layout.
            >= RdpgfxCapVersions.V100 => ((local.Flags | confirmed) & RdpgfxCapsFlags.AvcDisabled) == 0,
            _ => false
        };

        private void HandleResetGraphics(int fullPduLength, ReadOnlySpan<byte> body)
        {
            if (fullPduLength != ResetGraphicsTotalSize || body.Length < 12)
                throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, $"Invalid RDPGFX_RESET_GRAPHICS_PDU size {fullPduLength} (expected {ResetGraphicsTotalSize}).");

            uint width = BinaryPrimitives.ReadUInt32LittleEndian(body[0..4]);
            uint height = BinaryPrimitives.ReadUInt32LittleEndian(body[4..8]);
            uint monitorCount = BinaryPrimitives.ReadUInt32LittleEndian(body[8..12]);

            if (width == 0 || height == 0 || monitorCount == 0 ||
                width > HvRdpLimits.MaxSurfaceDimension ||
                height > HvRdpLimits.MaxSurfaceDimension ||
                monitorCount > MaxMonitors ||
                body.Length < 12 + (int)(monitorCount * 20u))
            {
                throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Invalid dimensions or monitorCount in RDPGFX_RESET_GRAPHICS_PDU.");
            }

            _frameStartTickMs = 0;
            if (!_owner._pipeline.ResetGraphics((int)width, (int)height, (ulong)Environment.TickCount64))
                throw new HvRdpProtocolException(HvRdpErrorCode.QuotaExceeded, $"ResetGraphics({width}x{height}) exceeded desktop limits.");

            _owner._onGraphicsReset?.Invoke((int)width, (int)height);
        }

        private void HandleCreateSurface(ReadOnlySpan<byte> body)
        {
            if (body.Length < 7)
                throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Truncated RDPGFX_CREATE_SURFACE_PDU.");

            ushort surfaceId = BinaryPrimitives.ReadUInt16LittleEndian(body[0..2]);
            ushort width = BinaryPrimitives.ReadUInt16LittleEndian(body[2..4]);
            ushort height = BinaryPrimitives.ReadUInt16LittleEndian(body[4..6]);
            byte pf = body[6];

            if (width == 0 || height == 0 || width > HvRdpLimits.MaxSurfaceDimension || height > HvRdpLimits.MaxSurfaceDimension)
                throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, $"Invalid surface dimensions {width}x{height}.");
            if (pf is not ((byte)GfxSurfacePixelFormat.Xrgb8888 or (byte)GfxSurfacePixelFormat.Argb8888))
                throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, $"Invalid RDPGFX pixelFormat 0x{pf:X2}.");

            if (!_owner._pipeline.CreateSurface(surfaceId, width, height, (GfxSurfacePixelFormat)pf))
                throw new HvRdpProtocolException(HvRdpErrorCode.QuotaExceeded, $"CreateSurface(id={surfaceId}, {width}x{height}) exceeded surface/VRAM quota.");
        }

        private void HandleEndFrame(ReadOnlySpan<byte> body)
        {
            if (body.Length < 4)
                throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Truncated RDPGFX_END_FRAME_PDU.");

            uint frameId = BinaryPrimitives.ReadUInt32LittleEndian(body[0..4]);
            ulong startTick = _frameStartTickMs;
            _frameStartTickMs = 0;
            ulong endStart = (ulong)Environment.TickCount64;
            uint totalDecoded = _owner._pipeline.EndFrame(frameId, endStart);
            ulong endFinish = (ulong)Environment.TickCount64;

            // Send RDPGFX_FRAME_ACKNOWLEDGE_PDU (20 bytes)
            Span<byte> ack = stackalloc byte[20];
            WriteHeader(ack, CmdFrameAcknowledge, 0, 20u);
            BinaryPrimitives.WriteUInt32LittleEndian(ack[8..12], QueueDepthUnavailable);
            BinaryPrimitives.WriteUInt32LittleEndian(ack[12..16], frameId);
            BinaryPrimitives.WriteUInt32LittleEndian(ack[16..20], totalDecoded);
            _send(ack);

            // Send RDPGFX_QOE_FRAME_ACKNOWLEDGE_PDU on RDPGFX 10.0 / 10.2+ (not 10.1 or 8.x)
            if (_confirmedVersion >= RdpgfxCapVersions.V100 && _confirmedVersion != RdpgfxCapVersions.V101)
            {
                ulong diffSe = startTick != 0 && endFinish >= startTick ? (endFinish - startTick) : 0;
                if (diffSe > 65000)
                    diffSe = 0;
                ulong diffEdr = endFinish >= endStart ? Math.Min(65000UL, endFinish - endStart) : 0;

                Span<byte> qoe = stackalloc byte[20];
                WriteHeader(qoe, CmdQoeFrameAcknowledge, 0, 20u);
                BinaryPrimitives.WriteUInt32LittleEndian(qoe[8..12], frameId);
                BinaryPrimitives.WriteUInt32LittleEndian(qoe[12..16], unchecked((uint)startTick));
                BinaryPrimitives.WriteUInt16LittleEndian(qoe[16..18], (ushort)diffSe);
                BinaryPrimitives.WriteUInt16LittleEndian(qoe[18..20], (ushort)diffEdr);
                _send(qoe);
            }
        }
    }
}

using HvRDP.Codecs;
using HvRDP.Protocol;

namespace HvRDP;

public sealed partial class HvRdpSession
{
    internal sealed class FastPathUpdateBridge(HvRdpSession owner) : IFastPathUpdateSink
    {
        public void OnPointerHidden()
        {
            owner._compositor.SetCursorShape([], 0, 0, 0, 0, out bool changed);
            if (changed)
                owner.SignalDispatcher();
        }

        private readonly NsCodecDecoder _nsc = new();
        private readonly RemoteFxDecoder _rfx = new();
        private readonly RleBitmapDecoder _rle = new();
        private readonly PlanarDecoder _planar = new();
        private readonly Region16 _rfxInvalid = new();
        private byte[] _decodeScratch = [];

        public void OnPointerDefault()
        {
            // Handled via OnPointerShape(s_defaultSystemArrow) right after OnPointerDefault in FastPathCodec.
        }

        public void OnPointerPosition(int x, int y)
        {
            if (owner._compositor.SetCursorPosition(x, y))
                owner.SignalDispatcher();
        }

        public void OnPointerShape(DecodedPointerImage image)
        {
            if (owner._compositor.SetCursorShape(image.BgraPixels, image.Width, image.Height, image.HotX, image.HotY, out bool changed) && changed)
                owner.SignalDispatcher();
        }

        private bool _inFrame, _surfaceUpdated;

        public void OnSurfaceBatchEnd()
        {
            if (!_inFrame && _surfaceUpdated)
            {
                _surfaceUpdated = false;
                owner.SignalDispatcher();
            }
        }

        internal void ResetFrame()
        {
            _inFrame = _surfaceUpdated = false;
            owner._compositor.SetSurfaceFrameOpen(false);
        }

        public void OnSurfaceFrameMarker(bool isBegin, uint frameId)
        {
            _inFrame = isBegin;
            owner._compositor.SetSurfaceFrameOpen(isBegin);
            if (!isBegin)
            {
                _surfaceUpdated = false;
                uint shareId = Volatile.Read(ref owner._activeShareId);
                ushort userCh = owner._activeUserChannelId;
                ushort ioCh = owner._activeIoChannelId;
                if (shareId != 0 && userCh != 0 && ioCh != 0)
                {
                    byte[] ackPayload = RdpActivationAndPdu.BuildSurfaceFrameAcknowledgeMcsPayload(
                        shareId,
                        userCh,
                        frameId,
                        securityLayer: null);
                    owner.EnqueueRawStaticChannelWrite(ioCh, ackPayload);
                }
                owner.SignalDispatcher();
            }
        }

        public void OnSurfaceBits(in SurfaceBitsCommand command)
        {
            int deskW = owner._classicWidth, deskH = owner._classicHeight;
            if (deskW <= 0 || deskH <= 0)
                return;

            int w = command.DestRight - command.DestLeft;
            int h = command.DestBottom - command.DestTop;
            if (w <= 0 || h <= 0 || command.Width <= 0 || command.Height <= 0)
                return;

            if (command.CodecId == 0 && command.BitsPerPixel == 8)
                throw IndexedColorUnsupported();

            if (command.CodecId == 0 && command.BitsPerPixel is 32 or 24 or 16 or 15)
            {
                if (command.Width >= w && command.Height >= h)
                {
                    _surfaceUpdated |= BlitUncompressedSubRectToCompositor(
                        command.DestLeft,
                        command.DestTop,
                        w,
                        h,
                        command.Width,
                        command.Height,
                        command.BitsPerPixel,
                        command.BitmapData.Span);
                }
                return;
            }

            if (command.CodecId == RdpActivationAndPdu.CodecIdNsCodec)
            {
                if (!EnsureScratch(command.Width, command.Height, out int stride))
                    return;

                if (_nsc.TryDecompress(
                    command.BitmapData.Span,
                    command.Width,
                    command.Height,
                    _decodeScratch,
                    stride,
                    0,
                    0,
                    command.Width,
                    command.Height,
                    dstHasAlpha: false,
                    flipVertical: true))
                {
                    var destRect = new HvRdpRect(command.DestLeft, command.DestTop, command.DestLeft + Math.Min(w, command.Width), command.DestTop + Math.Min(h, command.Height));
                    _surfaceUpdated |= owner._compositor.SubmitSubRectBgra32(deskW, deskH, destRect, _decodeScratch, stride, destRect.Height, bottomUp: false);
                }
                return;
            }

            if (command.CodecId is RdpActivationAndPdu.CodecIdRemoteFx or RdpActivationAndPdu.CodecIdImageRemoteFx)
            {
                int boxW = Math.Max(w, command.Width);
                int boxH = Math.Max(h, command.Height);
                int alignedW = (boxW + 63) & ~63;
                int alignedH = (boxH + 63) & ~63;
                if (!EnsureScratch(alignedW, alignedH, out int stride))
                    return;

                if (_rfx.TryDecode(
                    command.BitmapData.Span,
                    _decodeScratch,
                    stride,
                    dstHasAlpha: false,
                    alignedW,
                    alignedH,
                    destLeft: 0,
                    destTop: 0,
                    _rfxInvalid))
                {
                    ReadOnlySpan<HvRdpRect> rects = _rfxInvalid.Rectangles;
                    for (int i = 0; i < rects.Length; i++)
                    {
                        HvRdpRect r = rects[i];
                        int rx = r.Left;
                        int ry = r.Top;
                        if (rx < 0 || ry < 0 || r.Right > w || r.Bottom > h)
                        {
                            if (!CheckedRect.TryClamp(rx, ry, r.Right, r.Bottom, w, h, out r))
                                continue;
                            rx = r.Left;
                            ry = r.Top;
                        }

                        var deskRect = new HvRdpRect(command.DestLeft + rx, command.DestTop + ry, command.DestLeft + r.Right, command.DestTop + r.Bottom);
                        ReadOnlySpan<byte> subSlice = _decodeScratch.AsSpan(ry * stride + rx * 4);
                        _surfaceUpdated |= owner._compositor.SubmitSubRectBgra32(deskW, deskH, deskRect, subSlice, stride, r.Height, bottomUp: false);
                    }
                }
            }
        }

        public void OnLegacyBitmapUpdate(ReadOnlySpan<LegacyBitmapRectUpdate> rectangles)
        {
            int deskW = owner._classicWidth, deskH = owner._classicHeight;
            if (deskW <= 0 || deskH <= 0)
                return;

            bool any = false;
            for (int i = 0; i < rectangles.Length; i++)
            {
                ref readonly LegacyBitmapRectUpdate r = ref rectangles[i];
                int w = r.DestRight - r.DestLeft;
                int h = r.DestBottom - r.DestTop;
                if (w <= 0 || h <= 0 || r.Width <= 0 || r.Height <= 0)
                    continue;

                if (r.BitsPerPixel == 8) throw IndexedColorUnsupported();
                if (!r.IsCompressed)
                {
                    if (BlitUncompressedSubRectToCompositor(r.DestLeft, r.DestTop, w, h, r.Width, r.Height, r.BitsPerPixel, r.BitmapData.Span))
                        any = true;
                }
                else if (r.BitsPerPixel == 32)
                {
                    // 32-bpp compressed TS_BITMAP_DATA uses RDP 6.0 Planar (bottom-up).
                    if (!EnsureScratch(r.Width, r.Height, out int stride))
                        continue;

                    if (_planar.TryDecompress(
                        r.BitmapData.Span,
                        r.Width,
                        r.Height,
                        _decodeScratch,
                        stride,
                        0,
                        0,
                        r.Width,
                        r.Height,
                        dstHasAlpha: false,
                        flipVertical: true))
                    {
                        var destRect = new HvRdpRect(r.DestLeft, r.DestTop, r.DestLeft + Math.Min(w, r.Width), r.DestTop + Math.Min(h, r.Height));
                        if (owner._compositor.SubmitSubRectBgra32(deskW, deskH, destRect, _decodeScratch, stride, destRect.Height, bottomUp: false))
                            any = true;
                    }
                }
                else if (r.BitsPerPixel is 15 or 16 or 24)
                {
                    if (!EnsureScratch(r.Width, r.Height, out int stride))
                        continue;

                    if (_rle.TryDecompressToBgra32(
                        r.BitmapData.Span,
                        r.Width,
                        r.Height,
                        r.BitsPerPixel,
                        _decodeScratch,
                        stride,
                        0,
                        0,
                        r.Width,
                        r.Height,
                        flipVertical: true))
                    {
                        var destRect = new HvRdpRect(r.DestLeft, r.DestTop, r.DestLeft + Math.Min(w, r.Width), r.DestTop + Math.Min(h, r.Height));
                        if (owner._compositor.SubmitSubRectBgra32(deskW, deskH, destRect, _decodeScratch, stride, destRect.Height, bottomUp: false))
                            any = true;
                    }
                }
            }

            if (any)
                owner.SignalDispatcher();
        }

        private bool EnsureScratch(int width, int height, out int stride)
        {
            if (!CheckedRect.TryValidateSurface(width, height, HvRdpLimits.MaxFrameBufferBytes, out stride, out int totalBytes))
                return false;

            if (_decodeScratch.Length < totalBytes)
                _decodeScratch = new byte[totalBytes];
            return true;
        }

        private bool BlitUncompressedSubRectToCompositor(
            int destLeft,
            int destTop,
            int paintWidth,
            int paintHeight,
            int bitmapWidth,
            int bitmapHeight,
            int bpp,
            ReadOnlySpan<byte> srcData)
        {
            int deskW = owner._classicWidth, deskH = owner._classicHeight;
            if (paintWidth > bitmapWidth || paintHeight > bitmapHeight || deskW <= 0 || deskH <= 0)
                return false;

            var rect = new HvRdpRect(destLeft, destTop, destLeft + paintWidth, destTop + paintHeight);
            if (bpp == 32)
                return owner._compositor.SubmitSubRectBgra32(deskW, deskH, rect, srcData,
                    bitmapWidth * 4, bitmapHeight, bottomUp: true);

            if (bpp is not (15 or 16 or 24) || !EnsureScratch(bitmapWidth, bitmapHeight, out int stride))
                return false;

            return RleBitmapDecoder.TryConvertUncompressedToBgra32(srcData, bitmapWidth, bitmapHeight, bpp,
                    _decodeScratch, stride, 0, 0, paintWidth, paintHeight, flipVertical: true)
                && owner._compositor.SubmitSubRectBgra32(deskW, deskH, rect, _decodeScratch,
                    stride, paintHeight, bottomUp: false);
        }

        private static HvRdpProtocolException IndexedColorUnsupported()
            => new(HvRdpErrorCode.CodecError, "Indexed bitmap requires a negotiated color palette.");
    }
}

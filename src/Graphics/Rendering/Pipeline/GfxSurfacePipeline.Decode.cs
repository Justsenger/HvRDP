using System.Buffers;
using HvRDP.Codecs;
using HvRDP.Memory;

namespace HvRDP.Graphics;

internal sealed partial class GfxSurfacePipeline
{
    private readonly Region16 _invalid = new();

    // External providers and classic RemoteFX can write pixels before rejecting a
    // later block. Protect only the overlap with an earlier, unflushed command.
    private readonly ref struct PendingPixels : IDisposable
    {
        private readonly byte[]? _saved;
        private readonly HvRdpRect _bounds;
        private readonly GfxSurface _surface;

        internal PendingPixels(GfxSurface surface, HvRdpRect write)
        {
            _surface = surface;
            if (surface.PendingUpload is not { Count: > 0 } pending) return;
            foreach (var r in pending)
                _bounds = _bounds.UnionBounds(write.Intersect(r));
            if (_bounds.IsEmpty) return;
            _saved = ArrayPool<byte>.Shared.Rent(_bounds.Width * _bounds.Height * 4);
            Transfer(restore: false);
        }

        internal void Restore() => Transfer(restore: true);

        private void Transfer(bool restore)
        {
            if (_saved == null) return;
            int bytes = _bounds.Width * 4;
            for (int y = 0; y < _bounds.Height; y++)
            {
                var row = _surface.CpuMirror.AsSpan((_bounds.Top + y) * _surface.CpuStride + _bounds.Left * 4, bytes);
                var copy = _saved.AsSpan(y * bytes, bytes);
                if (restore) copy.CopyTo(row);
                else row.CopyTo(copy);
            }
        }

        public void Dispose()
        {
            if (_saved != null) ArrayPool<byte>.Shared.Return(_saved);
        }
    }

    public unsafe void WireToSurfaceUncompressed(ushort surfaceId, GfxSurfacePixelFormat format, HvRdpRect destRect, ReadOnlySpan<byte> bitmapData)
    {
        _activeHevc = false;
        _recordCodecMask(RdpgfxObservedCodecBits.Uncompressed);
        if (bitmapData.IsEmpty || destRect.IsEmpty)
            return;

        lock (_lock)
        {
            if (_disposed)
                return;

            GfxSurface? s = _store.FindSurfaceLocked(surfaceId);
            if (s is null)
                return;

            if (!CheckedRect.TryClamp(destRect.Left, destRect.Top, destRect.Right, destRect.Bottom, s.Width, s.Height, out HvRdpRect cr))
                return;

            int cmdWidth = destRect.Width;
            int cmdHeight = destRect.Height;
            int copyW = cr.Width;
            int copyH = cr.Height;
            long srcStride = (long)cmdWidth * 4L;
            if (cmdWidth < copyW || cmdHeight < copyH || srcStride > int.MaxValue || bitmapData.Length < copyH * srcStride)
                return;

            if (!_backend.EnsureCpuMirrorLocked(s, cr, syncExisting: false) || s.CpuMirror is null)
                return;

            int srcStride32 = (int)srcStride;
            int rowBytes = copyW * 4;
            int offX = cr.Left - destRect.Left;
            int offY = cr.Top - destRect.Top;

            bool opaqueInput = format == GfxSurfacePixelFormat.Xrgb8888 || s.PixelFormat == GfxSurfacePixelFormat.Xrgb8888;
            for (int y = 0; y < copyH; y++)
            {
                var src = bitmapData.Slice((offY + y) * srcStride32 + offX * 4, rowBytes);
                var dst = s.CpuMirror.AsSpan((cr.Top + y) * s.CpuStride + cr.Left * 4, rowBytes);
                if (!opaqueInput) src.CopyTo(dst);
                else
                {
                    fixed (byte* input = src, output = dst)
                        FrameCompositor.CopyOpaque(input, output, rowBytes);
                }
            }

            _backend.UploadCpuRectLocked(s, cr, _inFrame);
            s.RecordDirty(cr);
            _frameHasNewContent = true;
        }
    }

    public void WireToSurfaceAvc420(ushort surfaceId, ReadOnlySpan<HvRdpRect> regionRects, ReadOnlySpan<byte> annexB)
    {
        _activeHevc = false;
        _recordCodecMask(RdpgfxObservedCodecBits.Avc420);
        if (!_backend.IsHardwareD3D11 || annexB.IsEmpty)
            return;

        lock (_lock)
        {
            if (_disposed || !_backend.VideoEnabled(VideoCodecMask.H264))
                return;

            GfxSurface? s = _store.FindSurfaceLocked(surfaceId);
            if (s is null)
                return;

            _backend.FlushUploadsLocked();
            _frameHasNewContent = true;
            try
            {
                _backend.DecodeAvc420(s, regionRects, annexB);
            }
            catch (HvRdpProtocolException ex) when (ex.InnerException is DxgiVideoMftDecoder.VideoDecodeFailure { Status: int hr })
            {
                ObserveDeviceLoss(hr);
                throw;
            }
        }
    }

    public void WireToSurfaceHevc420(ushort surfaceId, ReadOnlySpan<HvRdpRect> regionRects, ReadOnlySpan<byte> annexB,
        ReadOnlySpan<byte> nalLengths = default, bool hasFrameAttributes = false, byte frameAttributes = 0)
    {
        _activeHevc = false;
        _ = hasFrameAttributes;
        _ = frameAttributes;
        _recordCodecMask(RdpgfxObservedCodecBits.Hevc420);
        if (!_backend.IsHardwareD3D11 || annexB.IsEmpty)
            return;

        lock (_lock)
        {
            if (_disposed || !_backend.VideoEnabled(VideoCodecMask.Hevc))
                return;

            GfxSurface? s = _store.FindSurfaceLocked(surfaceId);
            if (s is null)
                return;

            _backend.FlushUploadsLocked();
            _frameHasNewContent = true;
            try
            {
                if (_backend.DecodeHevc420(s, regionRects, annexB, nalLengths))
                    _activeHevc = _confirmedCapsVersion >= RdpgfxCapVersions.V112 &&
                        (_confirmedCapsFlags & RdpgfxCapsFlags.HevcEnable) != 0;
            }
            catch (HvRdpProtocolException ex) when (ex.InnerException is DxgiVideoMftDecoder.VideoDecodeFailure { Status: int hr })
            {
                ObserveDeviceLoss(hr);
                throw;
            }
        }
    }

    internal static bool ContinuesPrimarySequence(ReadOnlySpan<byte> payload) =>
        D3D11Backend.ContinuesPrimarySequence(payload);

    internal static bool SharedAuxiliary(ref bool? shared, bool isV2, bool hasMain, ReadOnlySpan<byte> stream) =>
        D3D11Backend.SharedAuxiliary(ref shared, isV2, hasMain, stream);

    internal static uint AuxiliaryWidth(uint surfaceWidth, uint textureWidth) =>
        D3D11Backend.AuxiliaryWidth(surfaceWidth, textureWidth);

    internal static D3D11ComInterop.GfxParamsCB SamplingParameters(uint width, uint height, uint extraZ,
        uint pass, uint auxiliaryHeight = 0) =>
        D3D11Backend.SamplingParameters(width, height, extraZ, pass, auxiliaryHeight);

    public void WireToSurfaceAvc444(
        ushort surfaceId,
        bool isV2,
        byte lc,
        ReadOnlySpan<HvRdpRect> rects0,
        ReadOnlySpan<byte> stream0,
        ReadOnlySpan<HvRdpRect> rects1,
        ReadOnlySpan<byte> stream1)
    {
        _activeHevc = false;
        _recordCodecMask(RdpgfxObservedCodecBits.Avc444);
        if (!_backend.IsHardwareD3D11)
            return;

        lock (_lock)
        {
            if (_disposed || !_backend.VideoEnabled(VideoCodecMask.H264))
                return;

            GfxSurface? s = _store.FindSurfaceLocked(surfaceId);
            if (s is null) return;

            _backend.FlushUploadsLocked();
            _frameHasNewContent = true;
            try
            {
                _backend.DecodeAvc444(s, isV2, lc, rects0, stream0, rects1, stream1);
            }
            catch (HvRdpProtocolException ex) when (ex.InnerException is DxgiVideoMftDecoder.VideoDecodeFailure { Status: int hr })
            {
                ObserveDeviceLoss(hr);
                throw;
            }
        }
    }

    // Windows can switch WIRE_TO_SURFACE_1 from AVC444v2 to NSCodec after a resize
    // and continue sending it on subsequent smaller surfaces.
    private void DecodeNsCodec(ushort id, HvRdpRect rect, GfxSurfacePixelFormat format, ReadOnlySpan<byte> data)
    {
        lock (_lock)
        {
            if (_disposed || _store.FindSurfaceLocked(id) is not { } s ||
                !CheckedRect.TryClamp(rect.Left, rect.Top, rect.Right, rect.Bottom, s.Width, s.Height, out var clipped) ||
                !_backend.EnsureCpuMirrorLocked(s, clipped, format == GfxSurfacePixelFormat.Argb8888) || s.CpuMirror is null)
                return;

            // GFX NSCodec rows are top-down, unlike classic SurfaceBits.
            if (!_nsCodec.TryDecompress(data, rect.Width, rect.Height, s.CpuMirror, s.CpuStride,
                rect.Left, rect.Top, s.Width, s.Height, format == GfxSurfacePixelFormat.Argb8888, flipVertical: false))
                return;

            _recordCodecMask(RdpgfxObservedCodecBits.NsCodec);
            s.CpuMirrorNeedsAlphaFix |= s.PixelFormat == GfxSurfacePixelFormat.Xrgb8888 &&
                format == GfxSurfacePixelFormat.Argb8888;
            _backend.UploadCpuRectLocked(s, clipped, _inFrame);
            s.RecordDirty(clipped);
            _frameHasNewContent = true;
        }
    }

    public void WireToSurfaceSoftwareCodec(
        ushort surfaceId,
        ushort codecId,
        GfxSurfacePixelFormat format,
        HvRdpRect destRect,
        ReadOnlySpan<byte> data, uint contextId = 0)
    {
        _activeHevc = false;
        if (codecId == RdpgfxCodecIds.NsCodec)
        {
            DecodeNsCodec(surfaceId, destRect, format, data);
            return;
        }

        switch (codecId)
        {
            case RdpgfxCodecIds.ClearCodec:
                _recordCodecMask(RdpgfxObservedCodecBits.ClearCodec);
                break;
            case RdpgfxCodecIds.CaProgressive:
            case RdpgfxCodecIds.CaProgressiveV2:
                _recordCodecMask(RdpgfxObservedCodecBits.Progressive);
                break;
            case RdpgfxCodecIds.Planar:
                _recordCodecMask(RdpgfxObservedCodecBits.Planar);
                break;
            case RdpgfxCodecIds.CaVideo:
                _recordCodecMask(RdpgfxObservedCodecBits.CaVideo);
                break;
        }

        if (_softwareCodecs is null || data.IsEmpty)
            return;

        if (codecId is RdpgfxCodecIds.CaProgressive or RdpgfxCodecIds.CaProgressiveV2 &&
            _softwareCodecs is GfxSoftwareCodecProvider provider)
        {
            DecodeProgressive(provider.Progressive, surfaceId, contextId, data, destRect);
            return;
        }

        lock (_lock)
        {
            if (_disposed)
                return;

            GfxSurface? s = _store.FindSurfaceLocked(surfaceId);
            if (s is null)
                return;

            switch (codecId)
            {
                case RdpgfxCodecIds.ClearCodec:
                {
                    if (!CheckedRect.TryClamp(destRect.Left, destRect.Top, destRect.Right, destRect.Bottom, s.Width, s.Height, out HvRdpRect cr))
                        return;

                    bool syncExisting = format == GfxSurfacePixelFormat.Argb8888 ||
                        _softwareCodecs.ClearCodecNeedsExistingPixels(data, destRect.Width, destRect.Height, cr);
                    if (!_backend.EnsureCpuMirrorLocked(s, cr, syncExisting) || s.CpuMirror is null)
                        return;

                    using var prior = _softwareCodecs is GfxSoftwareCodecProvider ? default : new PendingPixels(s, cr);
                    if (_softwareCodecs.TryDecodeClearCodec(data, destRect.Width, destRect.Height, s.CpuMirror, s.CpuStride, format, cr.Left, cr.Top, s.Width, s.Height))
                    {
                        s.CpuMirrorNeedsAlphaFix |= s.PixelFormat == GfxSurfacePixelFormat.Xrgb8888 &&
                            (format == GfxSurfacePixelFormat.Argb8888 || _softwareCodecs is not GfxSoftwareCodecProvider);
                        _backend.UploadCpuRectLocked(s, cr, _inFrame);
                        s.RecordDirty(cr);
                        _frameHasNewContent = true;
                    }
                    else
                    {
                        prior.Restore();
                        s.MarkGpuAhead(cr);
                    }
                    break;
                }

                case RdpgfxCodecIds.CaProgressive:
                case RdpgfxCodecIds.CaProgressiveV2:
                {
                    if (destRect.Left >= s.Width || destRect.Top >= s.Height)
                        return;

                    var fullR = new HvRdpRect(0, 0, s.Width, s.Height);
                    if (!_backend.EnsureCpuMirrorLocked(s, fullR, syncExisting: true) || s.CpuMirror is null)
                        return;

                    var invalid = _invalid;
                    invalid.Clear();
                    if (_softwareCodecs.TryDecodeProgressive(
                        surfaceId,
                        _activeFrameId,
                        isV2: codecId == RdpgfxCodecIds.CaProgressiveV2,
                        data,
                        s.CpuMirror,
                        s.CpuStride,
                        format,
                        s.Width,
                        s.Height,
                        destRect.Left,
                        destRect.Top,
                        invalid, contextId))
                    {
                        s.CpuMirrorNeedsAlphaFix |= s.PixelFormat == GfxSurfacePixelFormat.Xrgb8888 &&
                            _softwareCodecs is not GfxSoftwareCodecProvider;
                        _backend.UploadRegion16Locked(s, invalid, _inFrame);
                        if (_softwareCodecs.LastProgressiveWasUpgradeOnly)
                            _frameHasProgressiveUpgrade = true;
                        else
                            _frameHasNewContent = true;
                    }
                    else
                    {
                        s.MarkGpuAhead(fullR);
                    }
                    break;
                }

                case RdpgfxCodecIds.Planar:
                {
                    if (!CheckedRect.TryClamp(destRect.Left, destRect.Top, destRect.Right, destRect.Bottom, s.Width, s.Height, out HvRdpRect cr))
                        return;

                    bool syncExisting = format == GfxSurfacePixelFormat.Argb8888;
                    if (!_backend.EnsureCpuMirrorLocked(s, cr, syncExisting) || s.CpuMirror is null)
                        return;

                    if (_softwareCodecs.TryDecodePlanar(data, destRect.Width, destRect.Height, s.CpuMirror, s.CpuStride, format, cr))
                    {
                        s.CpuMirrorNeedsAlphaFix |= s.PixelFormat == GfxSurfacePixelFormat.Xrgb8888 &&
                            (format == GfxSurfacePixelFormat.Argb8888 || _softwareCodecs is not GfxSoftwareCodecProvider);
                        _backend.UploadCpuRectLocked(s, cr, _inFrame);
                        s.RecordDirty(cr);
                        _frameHasNewContent = true;
                    }
                    else
                    {
                        s.MarkGpuAhead(cr);
                    }
                    break;
                }

                case RdpgfxCodecIds.CaVideo:
                {
                    if (!CheckedRect.TryClamp(destRect.Left, destRect.Top, destRect.Right, destRect.Bottom, s.Width, s.Height, out HvRdpRect cr))
                        return;

                    if (!_backend.EnsureCpuMirrorLocked(s, cr, syncExisting: true) || s.CpuMirror is null)
                        return;

                    var invalid = _invalid;
                    invalid.Clear();
                    using var prior = new PendingPixels(s, new(cr.Left, cr.Top, s.Width, s.Height));
                    if (_softwareCodecs.TryDecodeRemoteFx(data, s.CpuMirror, s.CpuStride, format, s.Width, s.Height, destRect.Left, destRect.Top, invalid))
                    {
                        s.CpuMirrorNeedsAlphaFix |= s.PixelFormat == GfxSurfacePixelFormat.Xrgb8888 &&
                            _softwareCodecs is not GfxSoftwareCodecProvider;
                        _backend.UploadRegion16Locked(s, invalid, _inFrame);
                        _frameHasNewContent = true;
                    }
                    else
                    {
                        prior.Restore();
                        s.MarkGpuAhead(cr);
                    }
                    break;
                }
            }
        }
    }
}

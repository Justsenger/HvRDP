using HvRDP.Codecs;
using HvRDP.Memory;
using static HvRDP.Graphics.D3D11ComInterop;

namespace HvRDP.Graphics;

internal sealed unsafe partial class GfxSurfacePipeline : IDisposable
{
    public void WireToSurfaceUncompressed(ushort surfaceId, GfxSurfacePixelFormat format, HvRdpRect destRect, ReadOnlySpan<byte> bitmapData)
    {
        _activeHevc = false;
        _recordCodecMask(RdpgfxObservedCodecBits.Uncompressed);
        if (bitmapData.IsEmpty || destRect.IsEmpty)
            return;

        lock (_lock)
        {
            if (_disposed)
                return;

            GfxSurface? s = FindSurfaceLocked(surfaceId);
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

            if (!EnsureCpuMirrorLocked(s, cr, syncExisting: false) || s.CpuMirror is null)
                return;

            int srcStride32 = (int)srcStride;
            int rowBytes = copyW * 4;
            int offX = cr.Left - destRect.Left;
            int offY = cr.Top - destRect.Top;

            for (int y = 0; y < copyH; y++)
            {
                bitmapData.Slice((offY + y) * srcStride32 + offX * 4, rowBytes)
                    .CopyTo(s.CpuMirror.AsSpan((cr.Top + y) * s.CpuStride + cr.Left * 4, rowBytes));
            }

            if (format == GfxSurfacePixelFormat.Xrgb8888 || s.PixelFormat == GfxSurfacePixelFormat.Xrgb8888)
                ForceOpaqueAlpha(s.CpuMirror, s.CpuStride, cr);

            UploadCpuRectLocked(s, cr);
            s.RecordDirty(cr);
        }
    }

    public void WireToSurfaceAvc420(ushort surfaceId, ReadOnlySpan<HvRdpRect> regionRects, ReadOnlySpan<byte> annexB)
    {
        _activeHevc = false;
        _recordCodecMask(RdpgfxObservedCodecBits.Avc420);
        if (!_isHardwareD3D11 || annexB.IsEmpty)
            return;

        lock (_lock)
        {
            if (_disposed)
                return;

            GfxSurface? s = FindSurfaceLocked(surfaceId);
            if (s is null)
                return;

            s.MainDecoder ??= new DxgiVideoMftDecoder();
            int dec = s.MainDecoder.DecodeH264ToNv12(_dev, _ctx, _dxgiMgr, ref s.MainNv12, (uint)s.Width, (uint)s.Height, annexB);
            s.MainDecoder.CheckDecodeResult(dec);
            if (dec > 0 && s.MainNv12.SrvY != null && s.MainNv12.SrvUV != null && !regionRects.IsEmpty)
            {
                void** srvs = stackalloc void*[2] { s.MainNv12.SrvY, s.MainNv12.SrvUV };
                void* rtv = s.RtvBgra;
                int mw = Math.Min(s.Width, (int)s.MainNv12.Width);
                int mh = Math.Min(s.Height, (int)s.MainNv12.Height);

                DrawShaderBegin(_psAvc420, 1, &rtv, 2, srvs, (uint)s.Width, (uint)s.Height);
                BindSampling((uint)s.Width, (uint)s.Height, 0, 0);
                for (int i = 0; i < regionRects.Length; i++)
                {
                    if (!CheckedRect.TryClamp(regionRects[i].Left, regionRects[i].Top, regionRects[i].Right, regionRects[i].Bottom, mw, mh, out HvRdpRect cr))
                        continue;

                    DrawShaderQuad(cr, (uint)s.Width, (uint)s.Height, 0, 0);
                    s.MarkGpuAhead(cr);
                    s.RecordDirty(cr);
                }
                DrawShaderEnd();
            }
        }
    }

    public void WireToSurfaceHevc420(ushort surfaceId, ReadOnlySpan<HvRdpRect> regionRects, ReadOnlySpan<byte> annexB)
    {
        _activeHevc = false;
        _recordCodecMask(RdpgfxObservedCodecBits.Hevc420);
        if (!_isHardwareD3D11 || annexB.IsEmpty)
            return;

        lock (_lock)
        {
            if (_disposed)
                return;

            GfxSurface? s = FindSurfaceLocked(surfaceId);
            if (s is null)
                return;

            s.HevcDecoder ??= new DxgiVideoMftDecoder();
            int dec = s.HevcDecoder.DecodeHevcToNv12(_dev, _ctx, _dxgiMgr, ref s.HevcNv12, (uint)s.Width, (uint)s.Height, annexB);
            s.HevcDecoder.CheckDecodeResult(dec);
            if (dec > 0 && s.HevcNv12.SrvY != null && s.HevcNv12.SrvUV != null && !regionRects.IsEmpty)
            {
                void** srvs = stackalloc void*[2] { s.HevcNv12.SrvY, s.HevcNv12.SrvUV };
                void* rtv = s.RtvBgra;
                int mw = Math.Min(s.Width, (int)s.HevcNv12.Width);
                int mh = Math.Min(s.Height, (int)s.HevcNv12.Height);

                DrawShaderBegin(_psAvc420, 1, &rtv, 2, srvs, (uint)s.Width, (uint)s.Height);
                BindSampling((uint)s.Width, (uint)s.Height, 0, 0);
                for (int i = 0; i < regionRects.Length; i++)
                {
                    if (!CheckedRect.TryClamp(regionRects[i].Left, regionRects[i].Top, regionRects[i].Right, regionRects[i].Bottom, mw, mh, out HvRdpRect cr))
                        continue;

                    DrawShaderQuad(cr, (uint)s.Width, (uint)s.Height, 0, 0);
                    s.MarkGpuAhead(cr);
                    _activeHevc = _confirmedCapsVersion >= RdpgfxCapVersions.V112 &&
                        (_confirmedCapsFlags & RdpgfxCapsFlags.HevcEnable) != 0;
                    s.RecordDirty(cr);
                }
                DrawShaderEnd();
            }
        }
    }

    // 实测 AVC444 v1 的两路更新可共用一条 H.264 参考帧序列。首个辅助包
    // 只有非 IDR 切片时，空解码器既没有参数集也没有历史参考帧。
    internal static bool ContinuesPrimarySequence(ReadOnlySpan<byte> payload)
    {
        while (payload.Length >= 5)
        {
            int offset = payload.IndexOf("\0\0\x01"u8);
            if (offset < 0 || offset > payload.Length - 5)
                return false;
            byte header = payload[offset + 3];
            if ((header & 0x80) != 0)
                return false;
            int kind = header & 31;
            if (kind is not (6 or 9))
                return kind == 1;
            payload = payload[(offset + 4)..];
        }
        return false;
    }

    internal static bool SharedAuxiliary(ref bool? shared, bool isV2, bool hasMain, ReadOnlySpan<byte> stream)
    {
        if (isV2) return false;
        return shared ??= hasMain && ContinuesPrimarySequence(stream);
    }

    internal static uint AuxiliaryWidth(uint surfaceWidth, uint textureWidth) =>
        Math.Min((surfaceWidth + 15u) & ~15u, textureWidth);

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
        if (!_isHardwareD3D11)
            return;

        lock (_lock)
        {
            if (_disposed)
                return;

            GfxSurface? s = FindSurfaceLocked(surfaceId);
            if (s is null || !EnsureSurfaceYuv444Locked(s))
                return;

            int decMain = 0;
            int decAux = 0;

            if (lc is 0 or 1 && !stream0.IsEmpty)
            {
                s.MainDecoder ??= new DxgiVideoMftDecoder();
                decMain = s.MainDecoder.DecodeH264ToNv12(_dev, _ctx, _dxgiMgr, ref s.MainNv12, (uint)s.Width, (uint)s.Height, stream0);
                s.MainDecoder.CheckDecodeResult(decMain);
            }

            ReadOnlySpan<HvRdpRect> auxRects = lc == 0 ? rects1 : rects0;
            ReadOnlySpan<byte> auxStream = lc == 0 ? stream1 : stream0;
            if (lc is 0 or 2 && !auxStream.IsEmpty)
            {
                // 只共享解码历史。两份 NV12 输出保持独立，避免同一更新内互相覆盖。
                var decoder = SharedAuxiliary(ref s.SharedV1Stream, isV2, s.MainDecoder != null, auxStream)
                    ? s.MainDecoder!
                    : (s.AuxDecoder ??= new DxgiVideoMftDecoder());
                decAux = decoder.DecodeH264ToNv12(_dev, _ctx, _dxgiMgr, ref s.AuxNv12, (uint)s.Width, (uint)s.Height, auxStream);
                decoder.CheckDecodeResult(decAux);
            }

            bool haveMain = decMain > 0 && s.MainNv12.SrvY != null && s.MainNv12.SrvUV != null;
            bool haveAux = decAux > 0 && s.AuxNv12.SrvY != null && s.AuxNv12.SrvUV != null;

            if (haveMain && !rects0.IsEmpty)
            {
                void** rtvs = stackalloc void*[3] { s.RtvY444, s.RtvU444, s.RtvV444 };
                void** srvs = stackalloc void*[2] { s.MainNv12.SrvY, s.MainNv12.SrvUV };
                int mw = Math.Min(s.Width, (int)s.MainNv12.Width);
                int mh = Math.Min(s.Height, (int)s.MainNv12.Height);

                DrawShaderBegin(_psAvc444Luma, 3, rtvs, 2, srvs, (uint)s.Width, (uint)s.Height);
                BindSampling((uint)s.Width, (uint)s.Height, 0, 0);
                for (int i = 0; i < rects0.Length; i++)
                {
                    if (CheckedRect.TryClamp(rects0[i].Left, rects0[i].Top, rects0[i].Right, rects0[i].Bottom, mw, mh, out HvRdpRect cr))
                        DrawShaderQuad(cr, (uint)s.Width, (uint)s.Height, 0, 0);
                }
                DrawShaderEnd();
            }

            if (haveAux && !auxRects.IsEmpty)
            {
                // Inverse averaging reads the other three samples of a 2x2 cell.
                // If a cell straddles a dirty edge, finish the main image before
                // replacing its chroma. Only paint the exact auxiliary rectangles.
                if (haveMain)
                {
                    foreach (var r in auxRects)
                    {
                        if (((r.Left | r.Top | r.Right | r.Bottom) & 1) == 0) continue;
                        DrawAvc444Bgra(s, rects0, []);
                        haveMain = false;
                        break;
                    }
                }
                void** rtvs2 = stackalloc void*[2] { s.RtvU444, s.RtvV444 };
                void** srvs2 = stackalloc void*[2] { s.AuxNv12.SrvY, s.AuxNv12.SrvUV };
                int aw = Math.Min(s.Width, (int)s.AuxNv12.Width);
                int ah = Math.Min(s.Height, (int)s.AuxNv12.Height);
                uint alignedW = AuxiliaryWidth((uint)s.Width, s.AuxNv12.Width);

                if (isV2)
                {
                    DrawShaderBegin(_psAvc444ChromaV2, 2, rtvs2, 2, srvs2, (uint)s.Width, (uint)s.Height);
                    BindSampling((uint)s.Width, (uint)s.Height, alignedW, 0);
                    for (int i = 0; i < auxRects.Length; i++)
                    {
                        if (CheckedRect.TryClamp(auxRects[i].Left, auxRects[i].Top, auxRects[i].Right, auxRects[i].Bottom, aw, ah, out HvRdpRect cr))
                            DrawShaderQuad(ChromaFootprint(cr, aw, ah), (uint)s.Width, (uint)s.Height, alignedW, 0);
                    }
                    DrawShaderEnd();
                }
                else
                {
                    void* rtvU = s.RtvU444;
                    for (int i = 0; i < auxRects.Length; i++)
                    {
                        if (!CheckedRect.TryClamp(auxRects[i].Left, auxRects[i].Top, auxRects[i].Right, auxRects[i].Bottom, aw, ah, out HvRdpRect cr))
                            continue;

                        cr = ChromaFootprint(cr, aw, ah);
                        DrawChromaV1Rect(2, rtvs2, srvs2, cr, (uint)s.Width, (uint)s.Height, alignedW, 0, s.AuxNv12.Height);
                        if (cr.Bottom > (s.Height & ~15))
                            DrawChromaV1Rect(1, &rtvU, srvs2, cr, (uint)s.Width, (uint)s.Height, alignedW, 1, s.AuxNv12.Height);
                    }
                }
            }

            if (haveMain || haveAux)
                DrawAvc444Bgra(s, haveMain ? rects0 : [], haveAux ? auxRects : []);
        }
    }

    private static HvRdpRect ChromaFootprint(HvRdpRect r, int width, int height) =>
        new(r.Left, r.Top, Math.Min(width, (r.Right + 1) & ~1), Math.Min(height, (r.Bottom + 1) & ~1));

    private void DrawAvc444Bgra(GfxSurface s, ReadOnlySpan<HvRdpRect> main, ReadOnlySpan<HvRdpRect> auxiliary)
    {
        void** yuvSrvs = stackalloc void*[3] { s.SrvY444, s.SrvU444, s.SrvV444 };
        void* rtvBgra = s.RtvBgra;
        DrawShaderBegin(_psAvc444ToBgra, 1, &rtvBgra, 3, yuvSrvs, (uint)s.Width, (uint)s.Height);
        BindSampling((uint)s.Width, (uint)s.Height, 0, 0);
        int compareBudget = 256;
        for (int i = 0; i < main.Length + auxiliary.Length; i++)
        {
            var rect = i < main.Length ? main[i] : auxiliary[i - main.Length];
            if (!CheckedRect.TryClamp(rect.Left, rect.Top, rect.Right, rect.Bottom, s.Width, s.Height, out var cr))
                continue;
            bool covered = false;
            if (i >= main.Length)
            {
                for (int j = 0; j < main.Length && compareBudget > 0; j++)
                {
                    compareBudget--;
                    if (main[j].Contains(cr)) { covered = true; break; }
                }
            }
            if (covered) continue;
            DrawShaderQuad(cr, (uint)s.Width, (uint)s.Height, 0, 0);
            s.MarkGpuAhead(cr);
            s.RecordDirty(cr);
        }
        DrawShaderEnd();
    }

    // Windows can switch WIRE_TO_SURFACE_1 from AVC444v2 to NSCodec after a resize
    // and continue sending it on subsequent smaller surfaces.
    private void DecodeNsCodec(ushort id, HvRdpRect rect, GfxSurfacePixelFormat format, ReadOnlySpan<byte> data)
    {
        lock (_lock)
        {
            if (_disposed || FindSurfaceLocked(id) is not { } s ||
                !CheckedRect.TryClamp(rect.Left, rect.Top, rect.Right, rect.Bottom, s.Width, s.Height, out var clipped) ||
                !EnsureCpuMirrorLocked(s, clipped, format == GfxSurfacePixelFormat.Argb8888) || s.CpuMirror is null)
                return;

            // GFX NSCodec rows are top-down, unlike classic SurfaceBits.
            if (!_nsCodec.TryDecompress(data, rect.Width, rect.Height, s.CpuMirror, s.CpuStride,
                rect.Left, rect.Top, s.Width, s.Height, format == GfxSurfacePixelFormat.Argb8888, flipVertical: false))
                return;

            _recordCodecMask(RdpgfxObservedCodecBits.NsCodec);
            UploadCpuRectLocked(s, clipped);
            s.RecordDirty(clipped);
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

        lock (_lock)
        {
            if (_disposed)
                return;

            GfxSurface? s = FindSurfaceLocked(surfaceId);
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
                    if (!EnsureCpuMirrorLocked(s, cr, syncExisting) || s.CpuMirror is null)
                        return;

                    if (_softwareCodecs.TryDecodeClearCodec(data, destRect.Width, destRect.Height, s.CpuMirror, s.CpuStride, format, cr.Left, cr.Top, s.Width, s.Height))
                    {
                        UploadCpuRectLocked(s, cr);
                        s.RecordDirty(cr);
                    }
                    else
                    {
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
                    if (!EnsureCpuMirrorLocked(s, fullR, syncExisting: true) || s.CpuMirror is null)
                        return;

                    var invalid = new Region16();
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
                        UploadRegion16Locked(s, invalid);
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
                    if (!EnsureCpuMirrorLocked(s, cr, syncExisting) || s.CpuMirror is null)
                        return;

                    if (_softwareCodecs.TryDecodePlanar(data, destRect.Width, destRect.Height, s.CpuMirror, s.CpuStride, format, cr))
                    {
                        UploadCpuRectLocked(s, cr);
                        s.RecordDirty(cr);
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

                    if (!EnsureCpuMirrorLocked(s, cr, syncExisting: true) || s.CpuMirror is null)
                        return;

                    var invalid = new Region16();
                    if (_softwareCodecs.TryDecodeRemoteFx(data, s.CpuMirror, s.CpuStride, format, s.Width, s.Height, destRect.Left, destRect.Top, invalid))
                        UploadRegion16Locked(s, invalid);
                    else
                        s.MarkGpuAhead(cr);
                    break;
                }
            }
        }
    }

}

using HvRDP.Codecs;
using static HvRDP.Graphics.D3D11ComInterop;

namespace HvRDP.Graphics;

internal sealed unsafe partial class GfxSurfacePipeline
{
    private sealed class GfxSurface : IDisposable
    {
        public ushort SurfaceId;
        public int Width;
        public int Height;
        public GfxSurfacePixelFormat PixelFormat;

        public void* TexBgra;
        public void* RtvBgra;
        public void* TexMoveScratch;

        public void* TexY444;
        public void* TexU444;
        public void* TexV444;
        public void* RtvY444;
        public void* RtvU444;
        public void* RtvV444;
        public void* SrvY444;
        public void* SrvU444;
        public void* SrvV444;

        public DxgiVideoMftDecoder? MainDecoder;
        public DxgiVideoMftDecoder? AuxDecoder;
        public bool? SharedV1Stream;
        public DxgiVideoMftDecoder? HevcDecoder;

        public Nv12GpuTexture MainNv12;
        public Nv12GpuTexture AuxNv12;
        public Nv12GpuTexture HevcNv12;

        public byte[]? CpuMirror;
        public int CpuStride;
        public bool GpuAheadValid;
        public HvRdpRect GpuAheadBox;

        public readonly HvRdpRect[] FrameDirty = new HvRdpRect[FrameDirtyCap];
        public int FrameDirtyCount;
        public bool FrameDirtyFull;
        public void* SrvBgra;
        public ulong? WindowId;
        public int SourceWidth;
        public int SourceHeight;
        public int TargetWidth;
        public int TargetHeight;
        public int OriginX;
        public int OriginY;
        public bool HasContent;
        public int PaintMinX = int.MaxValue;
        public int PaintMinY = int.MaxValue;
        public int PaintMaxX;
        public int PaintMaxY;

        public void MarkGpuAhead(HvRdpRect rect)
        {
            if (rect.IsEmpty)
                return;
            if (!GpuAheadValid)
            {
                GpuAheadBox = rect;
                GpuAheadValid = true;
            }
            else
            {
                GpuAheadBox = GpuAheadBox.UnionBounds(rect);
            }
        }

        public void RecordDirty(HvRdpRect rect)
        {
            if (!CheckedRect.TryClamp(rect.Left, rect.Top, rect.Right, rect.Bottom, Width, Height, out HvRdpRect r))
                return;

            HasContent = true;
            if (r.Left < PaintMinX) PaintMinX = r.Left;
            if (r.Top < PaintMinY) PaintMinY = r.Top;
            if (r.Right > PaintMaxX) PaintMaxX = r.Right;
            if (r.Bottom > PaintMaxY) PaintMaxY = r.Bottom;

            if (FrameDirtyFull)
                return;

            for (int i = 0; i < FrameDirtyCount; i++)
            {
                HvRdpRect existing = FrameDirty[i];
                if (existing.Contains(r))
                    return;
                if (r.Contains(existing))
                {
                    FrameDirty[i] = r;
                    return;
                }
            }

            if (FrameDirtyCount < FrameDirtyCap)
                FrameDirty[FrameDirtyCount++] = r;
            else
                FrameDirtyFull = true;
        }

        public void FreeYuv444()
        {
            SafeRelease(ref SrvV444);
            SafeRelease(ref SrvU444);
            SafeRelease(ref SrvY444);
            SafeRelease(ref RtvV444);
            SafeRelease(ref RtvU444);
            SafeRelease(ref RtvY444);
            SafeRelease(ref TexV444);
            SafeRelease(ref TexU444);
            SafeRelease(ref TexY444);
        }

        public void Dispose()
        {
            MainDecoder?.Dispose();
            MainDecoder = null;
            AuxDecoder?.Dispose();
            AuxDecoder = null;
            HevcDecoder?.Dispose();
            HevcDecoder = null;

            MainNv12.Dispose();
            AuxNv12.Dispose();
            HevcNv12.Dispose();
            FreeYuv444();

            SafeRelease(ref TexMoveScratch);
            SafeRelease(ref SrvBgra);
            SafeRelease(ref RtvBgra);
            SafeRelease(ref TexBgra);
            CpuMirror = null;
        }
    }

    public bool ResetGraphics(int width, int height, ulong nowMs)
    {
        if (!IsValidSurfaceSize(width, height))
            return false;

        lock (_lock)
        {
            if (_disposed)
                return false;

            FreeAllSurfacesLocked();
            bool hadPublishedFrame = _pool.CurrentSequence > 0 || _totalFramesDecoded > 0;
            _activeHevc = false;
            _outputWidth = width;
            _outputHeight = height;
            _inFrame = false;
            _awaitingFullResizeFrame = hadPublishedFrame;
            _resizeDeferredPending = false;
            if (hadPublishedFrame)
                _resizeGateStartMs = nowMs;

            // RESETGRAPHICS replaces surfaces. The next ClearCodec band can still
            // reference slots numbered from the preceding desktop.
            _softwareCodecs?.ResetCodecs(resetClearCodec: false);
            return true;
        }
    }

    public bool CreateSurface(ushort surfaceId, int width, int height, GfxSurfacePixelFormat pixelFormat)
    {
        if (!IsValidSurfaceSize(width, height))
            return false;

        long bytes = BgraBytes(width, height);
        lock (_lock)
        {
            if (_disposed)
                return false;

            GfxSurface? existing = FindSurfaceLocked(surfaceId);
            long replaced = existing is not null ? BgraBytes(existing.Width, existing.Height) : 0;
            if ((existing is null && _surfaces.Count >= HvRdpLimits.MaxGfxSurfaces) ||
                _surfaceBytes - replaced + _cacheBytes + bytes > HvRdpLimits.MaxTotalSurfaceBytes)
            {
                return false;
            }

            if (existing is not null)
            {
                _surfaceBytes -= replaced;
                _softwareCodecs?.DeleteSurfaceContext(existing.SurfaceId);
                _ = _surfaces.Remove(existing);
                UnmapLocked(existing);
                existing.Dispose();
            }

            var s = new GfxSurface
            {
                SurfaceId = surfaceId,
                Width = width,
                Height = height,
                PixelFormat = pixelFormat,
            };

            if (_isHardwareD3D11)
            {
                D3D11_TEXTURE2D_DESC td = new()
                {
                    Width = (uint)width,
                    Height = (uint)height,
                    MipLevels = 1,
                    ArraySize = 1,
                    Format = DXGI_FORMAT_B8G8R8A8_UNORM,
                    SampleDesc = new DXGI_SAMPLE_DESC { Count = 1, Quality = 0 },
                    Usage = D3D11_USAGE_DEFAULT,
                    BindFlags = D3D11_BIND_RENDER_TARGET | D3D11_BIND_SHADER_RESOURCE,
                    CPUAccessFlags = 0,
                    MiscFlags = 0,
                };

                if (Failed(Device_CreateTexture2D(_dev, in td, out s.TexBgra)) || s.TexBgra == null ||
                    Failed(Device_CreateRenderTargetView(_dev, s.TexBgra, out s.RtvBgra)) || s.RtvBgra == null)
                {
                    s.Dispose();
                    return false;
                }

                Context_ClearRenderTargetView(_ctx, s.RtvBgra, 0.0f, 0.0f, 0.0f, 1.0f);
            }
            else
            {
                s.CpuStride = width * 4;
                s.CpuMirror = new byte[s.CpuStride * height];
                ForceOpaqueAlpha(s.CpuMirror, s.CpuStride, new HvRdpRect(0, 0, width, height));
            }

            _softwareCodecs?.CreateSurfaceContext(surfaceId, width, height);
            _surfaceBytes += bytes;
            _surfaces.Add(s);
            return true;
        }
    }

    internal void DeleteEncodingContext(ushort surfaceId, uint contextId)
    {
        lock (_lock) _softwareCodecs?.DeleteEncodingContext(surfaceId, contextId);
    }

    public void DeleteSurface(ushort surfaceId)
    {
        lock (_lock)
        {
            if (_disposed)
                return;

            _softwareCodecs?.DeleteSurfaceContext(surfaceId);

            for (int i = 0; i < _surfaces.Count; i++)
            {
                if (_surfaces[i].SurfaceId == surfaceId)
                {
                    GfxSurface victim = _surfaces[i];
                    _surfaceBytes -= BgraBytes(victim.Width, victim.Height);
                    _surfaces.RemoveAt(i);
                    UnmapLocked(victim);
                    victim.Dispose();
                    break;
                }
            }
        }
    }

    public void StartFrame(uint timestamp, uint frameId)
    {
        _ = timestamp;
        lock (_lock)
        {
            _inFrame = true;
            _activeFrameId = frameId;
        }
    }

    public uint EndFrame(uint frameId, ulong nowMs)
    {
        _ = frameId;
        Action[]? gpuCallbacks = null;
        bool wakeCpu = false;
        (int W, int H)? gpuDims = null;
        uint totalDecoded;

        lock (_lock)
        {
            _inFrame = false;
            totalDecoded = ++_totalFramesDecoded;
            if (!_disposed)
                PublishOutputLocked(nowMs, out gpuCallbacks, out wakeCpu, out gpuDims);
        }

        if (gpuDims.HasValue)
            _onGpuOutputDimensionsReady?.Invoke(gpuDims.Value.W, gpuDims.Value.H);
        if (wakeCpu)
            _signalDispatcher();
        if (gpuCallbacks is not null)
            InvokeCallbacksSafely(gpuCallbacks);

        return totalDecoded;
    }

    public void SolidFill(ushort surfaceId, byte b, byte g, byte r, ReadOnlySpan<HvRdpRect> rects)
    {
        if (rects.IsEmpty)
            return;

        lock (_lock)
        {
            if (_disposed)
                return;

            GfxSurface? s = FindSurfaceLocked(surfaceId);
            if (s is null)
                return;

            uint packed = 0xFF000000u | ((uint)r << 16) | ((uint)g << 8) | b;

            if (_isHardwareD3D11)
            {
                void* rtv = s.RtvBgra;
                DrawShaderBegin(_psSolidFill, 1, &rtv, 0, null, (uint)s.Width, (uint)s.Height);
                for (int i = 0; i < rects.Length; i++)
                {
                    if (!CheckedRect.TryClamp(rects[i].Left, rects[i].Top, rects[i].Right, rects[i].Bottom, s.Width, s.Height, out HvRdpRect cr))
                        continue;

                    DrawShaderQuad(cr, (uint)s.Width, (uint)s.Height, 0, packed);
                    s.MarkGpuAhead(cr);
                    s.RecordDirty(cr);
                }
                DrawShaderEnd();
            }
            else if (s.CpuMirror is not null)
            {
                for (int i = 0; i < rects.Length; i++)
                {
                    if (!CheckedRect.TryClamp(rects[i].Left, rects[i].Top, rects[i].Right, rects[i].Bottom, s.Width, s.Height, out HvRdpRect cr))
                        continue;

                    for (int y = cr.Top; y < cr.Bottom; y++)
                    {
                        Span<uint> row = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(
                            s.CpuMirror.AsSpan(y * s.CpuStride + cr.Left * 4, cr.Width * 4));
                        row.Fill(packed);
                    }
                    s.RecordDirty(cr);
                }
            }
        }
    }

    public void SurfaceToSurface(ushort srcSurfaceId, ushort dstSurfaceId, HvRdpRect srcRect, ReadOnlySpan<(int X, int Y)> destPoints)
    {
        if (srcRect.IsEmpty || destPoints.IsEmpty)
            return;

        lock (_lock)
        {
            if (_disposed)
                return;

            GfxSurface? src = FindSurfaceLocked(srcSurfaceId);
            GfxSurface? dst = FindSurfaceLocked(dstSurfaceId);
            if (src is null || dst is null)
                return;

            if (!CheckedRect.TryClamp(srcRect.Left, srcRect.Top, srcRect.Right, srcRect.Bottom, src.Width, src.Height, out HvRdpRect clampedSrc))
                return;

            int sl = clampedSrc.Left;
            int st = clampedSrc.Top;
            int sr = clampedSrc.Right;
            int sb = clampedSrc.Bottom;
            int copyW = clampedSrc.Width;
            int copyH = clampedSrc.Height;

            bool anyOverlap = false;
            if (ReferenceEquals(src, dst))
            {
                for (int i = 0; i < destPoints.Length; i++)
                {
                    var (dx, dy) = destPoints[i];
                    if (dx < 0 || dy < 0 || dx >= dst.Width || dy >= dst.Height)
                        continue;
                    int cw = Math.Min(copyW, dst.Width - dx);
                    int ch = Math.Min(copyH, dst.Height - dy);
                    if (cw > 0 && ch > 0 && dx < sr && (dx + cw) > sl && dy < sb && (dy + ch) > st)
                    {
                        anyOverlap = true;
                        break;
                    }
                }
            }

            if (_isHardwareD3D11)
            {
                if (anyOverlap && dst.TexMoveScratch == null)
                {
                    D3D11_TEXTURE2D_DESC td = new()
                    {
                        Width = (uint)dst.Width,
                        Height = (uint)dst.Height,
                        MipLevels = 1,
                        ArraySize = 1,
                        Format = DXGI_FORMAT_B8G8R8A8_UNORM,
                        SampleDesc = new DXGI_SAMPLE_DESC { Count = 1, Quality = 0 },
                        Usage = D3D11_USAGE_DEFAULT,
                        BindFlags = D3D11_BIND_SHADER_RESOURCE,
                        CPUAccessFlags = 0,
                        MiscFlags = 0,
                    };
                    _ = Device_CreateTexture2D(_dev, in td, out dst.TexMoveScratch);
                }

                if (anyOverlap && dst.TexMoveScratch == null)
                {
                    if (!EnsureCpuMirrorLocked(src, clampedSrc, syncExisting: true))
                        throw new HvRdpProtocolException(HvRdpErrorCode.CodecError, "Unable to stage overlapping surface copy.");
                    goto CpuCopy;
                }
                bool useScratch = anyOverlap;
                if (useScratch)
                {
                    D3D11_BOX fullBox = new() { Left = (uint)sl, Top = (uint)st, Front = 0, Right = (uint)sr, Bottom = (uint)sb, Back = 1 };
                    Context_CopySubresourceRegion(_ctx, dst.TexMoveScratch, 0, 0, 0, 0, src.TexBgra, 0, &fullBox);
                }

                for (int i = 0; i < destPoints.Length; i++)
                {
                    var (dx, dy) = destPoints[i];
                    if (dx < 0 || dy < 0 || dx >= dst.Width || dy >= dst.Height)
                        continue;
                    int cw = Math.Min(copyW, dst.Width - dx);
                    int ch = Math.Min(copyH, dst.Height - dy);
                    if (cw <= 0 || ch <= 0)
                        continue;

                    if (useScratch)
                    {
                        D3D11_BOX tbox = new() { Left = 0, Top = 0, Front = 0, Right = (uint)cw, Bottom = (uint)ch, Back = 1 };
                        Context_CopySubresourceRegion(_ctx, dst.TexBgra, 0, (uint)dx, (uint)dy, 0, dst.TexMoveScratch, 0, &tbox);
                    }
                    else
                    {
                        D3D11_BOX sbox = new() { Left = (uint)sl, Top = (uint)st, Front = 0, Right = (uint)(sl + cw), Bottom = (uint)(st + ch), Back = 1 };
                        Context_CopySubresourceRegion(_ctx, dst.TexBgra, 0, (uint)dx, (uint)dy, 0, src.TexBgra, 0, &sbox);
                    }

                    var drect = new HvRdpRect(dx, dy, dx + cw, dy + ch);
                    dst.MarkGpuAhead(drect);
                    dst.RecordDirty(drect);
                }
                return;
            }
        CpuCopy:
            if (src.CpuMirror is not null && dst.CpuMirror is not null)
            {
                int scratchStride = copyW * 4;
                byte[] scratch = new byte[scratchStride * copyH];
                for (int y = 0; y < copyH; y++)
                {
                    src.CpuMirror.AsSpan((st + y) * src.CpuStride + sl * 4, scratchStride)
                        .CopyTo(scratch.AsSpan(y * scratchStride, scratchStride));
                }

                for (int i = 0; i < destPoints.Length; i++)
                {
                    var (dx, dy) = destPoints[i];
                    if (dx < 0 || dy < 0 || dx >= dst.Width || dy >= dst.Height)
                        continue;
                    int cw = Math.Min(copyW, dst.Width - dx);
                    int ch = Math.Min(copyH, dst.Height - dy);
                    if (cw <= 0 || ch <= 0)
                        continue;

                    int rowBytes = cw * 4;
                    for (int y = 0; y < ch; y++)
                    {
                        scratch.AsSpan(y * scratchStride, rowBytes)
                            .CopyTo(dst.CpuMirror.AsSpan((dy + y) * dst.CpuStride + dx * 4, rowBytes));
                    }

                    var written = new HvRdpRect(dx, dy, dx + cw, dy + ch);
                    UploadCpuRectLocked(dst, written);
                    dst.RecordDirty(written);
                }
            }
        }
    }
}

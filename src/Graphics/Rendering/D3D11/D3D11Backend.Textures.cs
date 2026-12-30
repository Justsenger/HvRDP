using HvRDP.Codecs;
using static HvRDP.Graphics.D3D11ComInterop;

namespace HvRDP.Graphics;

internal sealed unsafe partial class D3D11Backend
{
    internal bool CreateTexture(GfxSurface s)
    {
        int width = s.Width, height = s.Height;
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
        return true;
    }

    internal void Fill(GfxSurface s, uint packed, ReadOnlySpan<HvRdpRect> rects)
    {
        void* rtv = s.RtvBgra;
        try
        {
            DrawShaderBegin(_psSolidFill, 1, &rtv, 0, null, (uint)s.Width, (uint)s.Height);
            for (int i = 0; i < rects.Length; i++)
            {
                if (!CheckedRect.TryClamp(rects[i].Left, rects[i].Top, rects[i].Right, rects[i].Bottom, s.Width, s.Height, out HvRdpRect cr))
                    continue;

                TextureWriting?.Invoke(s);
                DrawShaderQuad(cr, (uint)s.Width, (uint)s.Height, 0, packed);
                s.MarkGpuAhead(cr);
                s.RecordDirty(cr);
            }
        }
        finally
        {
            DrawShaderEnd();
        }
    }

    internal bool TryCopy(GfxSurface src, GfxSurface dst, HvRdpRect clampedSrc,
        ReadOnlySpan<(int X, int Y)> destPoints, bool anyOverlap)
    {
        if (src.TexBgra == null || dst.TexBgra == null || !clampedSrc.IsWithin(src.Width, src.Height))
            throw new HvRdpProtocolException(HvRdpErrorCode.CodecError, "Invalid surface copy.");

        int sl = clampedSrc.Left, st = clampedSrc.Top;
        int copyW = Math.Min(clampedSrc.Width, dst.Width), copyH = Math.Min(clampedSrc.Height, dst.Height);
        if (copyW <= 0 || copyH <= 0) return true;
        // 同一子资源即使矩形不相交，也先保存一次源快照。
        bool useScratch = anyOverlap || src.TexBgra == dst.TexBgra;
        if (useScratch && dst.TexMoveScratch == null)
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
            if (Failed(Device_CreateTexture2D(_dev, in td, out dst.TexMoveScratch)))
                SafeRelease(ref dst.TexMoveScratch);
        }

        if (useScratch && dst.TexMoveScratch == null)
        {
            if (!EnsureCpuMirrorLocked(src, clampedSrc, syncExisting: true))
                throw new HvRdpProtocolException(HvRdpErrorCode.CodecError, "Unable to stage overlapping surface copy.");
            return false;
        }
        if (useScratch)
        {
            D3D11_BOX fullBox = new()
            {
                Left = (uint)sl, Top = (uint)st, Front = 0,
                Right = (uint)(sl + copyW), Bottom = (uint)(st + copyH), Back = 1,
            };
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

            TextureWriting?.Invoke(dst);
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
        return true;
    }

    internal void* RenderCanvas(GfxSurface canvas, GfxSurface active, List<GfxSurface> mappings, int w, int h)
    {
        List<GfxSurface>? newViews = null;
        bool complete = false;
        try
        {
            if (canvas.TexBgra == null)
            {
                D3D11_TEXTURE2D_DESC desc = new()
                {
                    Width = (uint)w, Height = (uint)h, MipLevels = 1, ArraySize = 1,
                    Format = DXGI_FORMAT_B8G8R8A8_UNORM,
                    SampleDesc = new DXGI_SAMPLE_DESC { Count = 1 },
                    Usage = D3D11_USAGE_DEFAULT, BindFlags = D3D11_BIND_RENDER_TARGET,
                };
                if (Failed(Device_CreateTexture2D(_dev, in desc, out canvas.TexBgra)) || canvas.TexBgra == null ||
                    Failed(Device_CreateRenderTargetView(_dev, canvas.TexBgra, out canvas.RtvBgra)))
                    return null;
            }

            void* rtv = canvas.RtvBgra;
            if (rtv == null) return null;
            Context_ClearRenderTargetView(_ctx, rtv, 0, 0, 0, 1);
            foreach (var s in mappings)
            {
                if (!s.HasContent || s.WindowId != active.WindowId || s.OriginX >= w || s.OriginY >= h)
                    continue;
                if (s.TexBgra == null || s.TexBgra == canvas.TexBgra)
                    return null;
                if (s.SrvBgra == null)
                {
                    (newViews ??= []).Add(s);
                    if (Failed(Device_CreateShaderResourceView(_dev, s.TexBgra, null, out s.SrvBgra)) || s.SrvBgra == null)
                        return null;
                }
                void* srv = s.SrvBgra;
                var target = new HvRdpRect(s.OriginX, s.OriginY, s.OriginX + s.TargetWidth, s.OriginY + s.TargetHeight);
                DrawShaderRect(_psScaleBgra, 1, &rtv, 1, &srv, target, (uint)w, (uint)h, (uint)s.SourceWidth, (uint)s.SourceHeight);
            }
            complete = true;
            return canvas.TexBgra;
        }
        finally
        {
            if (!complete)
            {
                if (newViews != null)
                    foreach (var s in newViews) SafeRelease(ref s.SrvBgra);
                canvas.Dispose();
            }
        }
    }

    internal bool TryCreateCacheTexture(int w, int h, out void* texture)
    {
        D3D11_TEXTURE2D_DESC td = new()
        {
            Width = (uint)w,
            Height = (uint)h,
            MipLevels = 1,
            ArraySize = 1,
            Format = DXGI_FORMAT_B8G8R8A8_UNORM,
            SampleDesc = new DXGI_SAMPLE_DESC { Count = 1, Quality = 0 },
            Usage = D3D11_USAGE_DEFAULT,
            BindFlags = D3D11_BIND_SHADER_RESOURCE,
            CPUAccessFlags = 0,
            MiscFlags = 0,
        };

        if (Succeeded(Device_CreateTexture2D(_dev, in td, out texture)) && texture != null)
            return true;
        SafeRelease(ref texture);
        return false;
    }

    internal void CopyRegion(void* destination, int dx, int dy, void* source, HvRdpRect sourceRect)
    {
        if (source == null || destination == null || destination == source)
            throw new HvRdpProtocolException(HvRdpErrorCode.CodecError, "Invalid cache copy resources.");

        Texture2D_GetDesc(source, out var src);
        Texture2D_GetDesc(destination, out var dst);
        if (!sourceRect.IsWithin((int)src.Width, (int)src.Height) ||
            !CheckedRect.TryValidate(dx, dy, sourceRect.Width, sourceRect.Height, (int)dst.Width, (int)dst.Height, out _))
            throw new HvRdpProtocolException(HvRdpErrorCode.CodecError, "Invalid cache copy bounds.");

        D3D11_BOX box = new()
        {
            Left = (uint)sourceRect.Left, Top = (uint)sourceRect.Top, Front = 0,
            Right = (uint)sourceRect.Right, Bottom = (uint)sourceRect.Bottom, Back = 1,
        };
        Context_CopySubresourceRegion(_ctx, destination, 0, (uint)dx, (uint)dy, 0, source, 0, &box);
    }
}

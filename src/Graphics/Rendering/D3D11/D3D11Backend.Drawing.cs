using HvRDP.Codecs;
using static HvRDP.Graphics.D3D11ComInterop;

namespace HvRDP.Graphics;

internal sealed unsafe partial class D3D11Backend
{
    internal void UploadRegion16Locked(GfxSurface s, Region16 region)
    {
        ReadOnlySpan<HvRdpRect> rects = region.Rectangles;
        if (rects.IsEmpty)
            return;

        long sumArea = 0;
        HvRdpRect bbox = default;
        int valid = 0;

        for (int i = 0; i < rects.Length; i++)
        {
            if (!CheckedRect.TryClamp(rects[i].Left, rects[i].Top, rects[i].Right, rects[i].Bottom, s.Width, s.Height, out HvRdpRect r))
                continue;

            sumArea += (long)r.Width * r.Height;
            bbox = valid == 0 ? r : bbox.UnionBounds(r);
            valid++;
        }

        if (valid == 0)
            return;

        long bboxArea = (long)bbox.Width * bbox.Height;
        if (valid == 1 || sumArea == bboxArea)
        {
            UploadCpuRectLocked(s, bbox);
            s.RecordDirty(bbox);
            return;
        }

        bool havePending = false;
        HvRdpRect pending = default;
        for (int i = 0; i < rects.Length; i++)
        {
            if (!CheckedRect.TryClamp(rects[i].Left, rects[i].Top, rects[i].Right, rects[i].Bottom, s.Width, s.Height, out HvRdpRect rr))
                continue;

            if (havePending && rr.Left == pending.Left && rr.Right == pending.Right && rr.Top == pending.Bottom)
            {
                pending = new HvRdpRect(pending.Left, pending.Top, pending.Right, rr.Bottom);
            }
            else if (havePending && rr.Top == pending.Top && rr.Bottom == pending.Bottom && rr.Left == pending.Right)
            {
                pending = new HvRdpRect(pending.Left, pending.Top, rr.Right, pending.Bottom);
            }
            else
            {
                if (havePending)
                {
                    UploadCpuRectLocked(s, pending);
                    s.RecordDirty(pending);
                }
                pending = rr;
                havePending = true;
            }
        }

        if (havePending)
        {
            UploadCpuRectLocked(s, pending);
            s.RecordDirty(pending);
        }
    }

    private bool EnsureStagingLocked(int w, int h)
    {
        if (_stagingTex != null && _stagingW >= w && _stagingH >= h)
            return true;

        SafeRelease(ref _stagingTex);
        _stagingW = 0;
        _stagingH = 0;

        D3D11_TEXTURE2D_DESC td = new()
        {
            Width = (uint)w,
            Height = (uint)h,
            MipLevels = 1,
            ArraySize = 1,
            Format = DXGI_FORMAT_B8G8R8A8_UNORM,
            SampleDesc = new DXGI_SAMPLE_DESC { Count = 1, Quality = 0 },
            Usage = D3D11_USAGE_STAGING,
            BindFlags = 0,
            CPUAccessFlags = D3D11_CPU_ACCESS_READ,
            MiscFlags = 0,
        };

        if (Failed(Device_CreateTexture2D(_dev, in td, out _stagingTex)) || _stagingTex == null)
        {
            SafeRelease(ref _stagingTex);
            return false;
        }

        _stagingW = w;
        _stagingH = h;
        return true;
    }

    private bool EnsureSurfaceYuv444Locked(GfxSurface s)
    {
        if (s.TexY444 != null && s.TexU444 != null && s.TexV444 != null &&
            s.RtvY444 != null && s.RtvU444 != null && s.RtvV444 != null &&
            s.SrvY444 != null && s.SrvU444 != null && s.SrvV444 != null)
        {
            return true;
        }

        s.FreeYuv444();
        D3D11_TEXTURE2D_DESC td = new()
        {
            Width = (uint)s.Width,
            Height = (uint)s.Height,
            MipLevels = 1,
            ArraySize = 1,
            Format = DXGI_FORMAT_R8_UNORM,
            SampleDesc = new DXGI_SAMPLE_DESC { Count = 1, Quality = 0 },
            Usage = D3D11_USAGE_DEFAULT,
            BindFlags = D3D11_BIND_RENDER_TARGET | D3D11_BIND_SHADER_RESOURCE,
            CPUAccessFlags = 0,
            MiscFlags = 0,
        };

        bool ready = false;
        try
        {
            ready = Succeeded(Device_CreateTexture2D(_dev, in td, out s.TexY444)) && s.TexY444 != null &&
                Succeeded(Device_CreateTexture2D(_dev, in td, out s.TexU444)) && s.TexU444 != null &&
                Succeeded(Device_CreateTexture2D(_dev, in td, out s.TexV444)) && s.TexV444 != null &&
                Succeeded(Device_CreateRenderTargetView(_dev, s.TexY444, out s.RtvY444)) && s.RtvY444 != null &&
                Succeeded(Device_CreateRenderTargetView(_dev, s.TexU444, out s.RtvU444)) && s.RtvU444 != null &&
                Succeeded(Device_CreateRenderTargetView(_dev, s.TexV444, out s.RtvV444)) && s.RtvV444 != null &&
                Succeeded(Device_CreateShaderResourceView(_dev, s.TexY444, null, out s.SrvY444)) && s.SrvY444 != null &&
                Succeeded(Device_CreateShaderResourceView(_dev, s.TexU444, null, out s.SrvU444)) && s.SrvU444 != null &&
                Succeeded(Device_CreateShaderResourceView(_dev, s.TexV444, null, out s.SrvV444)) && s.SrvV444 != null;
            return ready;
        }
        finally
        {
            if (!ready) s.FreeYuv444();
        }
    }

    private void DrawShaderBegin(void* ps, uint numRtv, void** rtvs, uint numSrv, void** srvs, uint surfW, uint surfH)
    {
        Context_RSSetState(_ctx, _rsNone);
        D3D11_VIEWPORT vp = new()
        {
            TopLeftX = 0.0f,
            TopLeftY = 0.0f,
            Width = surfW,
            Height = surfH,
            MinDepth = 0.0f,
            MaxDepth = 1.0f,
        };
        Context_RSSetViewports(_ctx, in vp);
        Context_OMSetRenderTargets(_ctx, numRtv, rtvs, null);
        Context_VSSetShader(_ctx, _vsQuad);
        void* cb = _paramsCb;
        Context_VSSetConstantBuffers(_ctx, 0, 1, &cb);
        Context_PSSetShader(_ctx, ps);
        Context_PSSetConstantBuffers(_ctx, 0, 1, &cb);
        if (numSrv > 0)
            Context_PSSetShaderResources(_ctx, 0, numSrv, srvs);
        Context_IASetPrimitiveTopology(_ctx, D3D11_PRIMITIVE_TOPOLOGY_TRIANGLESTRIP);
    }

    internal static GfxParamsCB SamplingParameters(uint width, uint height, uint extraZ, uint pass,
        uint auxiliaryHeight = 0) => new()
    {
        DstRight = width, DstBottom = auxiliaryHeight == 0 ? height : auxiliaryHeight,
        SurfW = width, SurfH = height, ExtraZ = extraZ, ExtraW = pass
    };

    private void BindSampling(uint width, uint height, uint extraZ, uint pass, uint auxiliaryHeight = 0)
    {
        var sampling = SamplingParameters(width, height, extraZ, pass, auxiliaryHeight);
        void* buffer = _samplingCb;
        Context_UpdateSubresource(_ctx, buffer, 0, null, &sampling, 0, 0);
        Context_PSSetConstantBuffers(_ctx, 0, 1, &buffer);
    }

    private void DrawShaderQuad(HvRdpRect rect, uint surfW, uint surfH, uint extraZ, uint extraW)
    {
        if (rect.IsEmpty)
            return;

        GfxParamsCB cb = new()
        {
            DstLeft = (uint)rect.Left,
            DstTop = (uint)rect.Top,
            DstRight = (uint)rect.Right,
            DstBottom = (uint)rect.Bottom,
            SurfW = surfW,
            SurfH = surfH,
            ExtraZ = extraZ,
            ExtraW = extraW,
        };
        Context_UpdateSubresource(_ctx, _paramsCb, 0, null, &cb, 0, 0);
        Context_Draw(_ctx, 4, 0);
    }

    private void DrawShaderEnd()
    {
        void** nullViews = stackalloc void*[4] { null, null, null, null };
        Context_PSSetShaderResources(_ctx, 0, 4, nullViews);
        Context_OMSetRenderTargets(_ctx, 4, nullViews, null);
    }

    private void DrawShaderRect(void* ps, uint numRtv, void** rtvs, uint numSrv, void** srvs, HvRdpRect rect, uint surfW, uint surfH, uint extraZ, uint extraW)
    {
        if (rect.IsEmpty)
            return;
        try
        {
            DrawShaderBegin(ps, numRtv, rtvs, numSrv, srvs, surfW, surfH);
            DrawShaderQuad(rect, surfW, surfH, extraZ, extraW);
        }
        finally
        {
            DrawShaderEnd();
        }
    }

    private void DrawChromaV1Rect(uint numRtv, void** rtvs, void** srvs, HvRdpRect rect, uint surfW, uint surfH, uint alignedWidth, uint pass, uint auxiliaryHeight)
    {
        if (rect.IsEmpty)
            return;
        try
        {
            DrawShaderBegin(_psAvc444ChromaV1, numRtv, rtvs, 2, srvs, surfW, surfH);
            // 顶点着色器只绘制本次更新区域。像素着色器以整张表面为原点读取
            // 16 行一组的色度数据，局部矩形不能改变组内的行号。
            BindSampling(surfW, surfH, alignedWidth, pass, auxiliaryHeight);
            DrawShaderQuad(rect, surfW, surfH, alignedWidth, pass);
        }
        finally
        {
            DrawShaderEnd();
        }
    }
}

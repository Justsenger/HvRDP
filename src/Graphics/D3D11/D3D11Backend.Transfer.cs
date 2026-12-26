using HvRDP.Codecs;
using static HvRDP.Graphics.D3D11ComInterop;

namespace HvRDP.Graphics;

internal sealed unsafe partial class D3D11Backend
{
    internal bool SurfaceLooksTransitionalBlackLocked(GfxSurface s)
    {
        if (s.Width < 8 || s.Height < 8)
            return false;

        Span<int> xs =
        [
            s.Width / 6, (s.Width * 2) / 6,
            (s.Width * 4) / 6, (s.Width * 5) / 6,
            s.Width / 6, (s.Width * 2) / 6,
            (s.Width * 4) / 6, (s.Width * 5) / 6,
        ];
        Span<int> ys =
        [
            s.Height / 6, (s.Height * 2) / 6,
            s.Height / 6, (s.Height * 2) / 6,
            (s.Height * 4) / 6, (s.Height * 5) / 6,
            (s.Height * 4) / 6, (s.Height * 5) / 6,
        ];

        Span<bool> qLit = stackalloc bool[4];

        if (_isHardwareD3D11)
        {
            if (s.TexBgra == null)
                return false;

            if (_probeTex == null)
            {
                D3D11_TEXTURE2D_DESC td = new()
                {
                    Width = 8,
                    Height = 1,
                    MipLevels = 1,
                    ArraySize = 1,
                    Format = DXGI_FORMAT_B8G8R8A8_UNORM,
                    SampleDesc = new DXGI_SAMPLE_DESC { Count = 1, Quality = 0 },
                    Usage = D3D11_USAGE_STAGING,
                    BindFlags = 0,
                    CPUAccessFlags = D3D11_CPU_ACCESS_READ,
                    MiscFlags = 0,
                };
                if (Failed(Device_CreateTexture2D(_dev, in td, out _probeTex)) || _probeTex == null)
                    return false;
            }

            for (int i = 0; i < 8; i++)
            {
                D3D11_BOX box = new()
                {
                    Left = (uint)xs[i],
                    Top = (uint)ys[i],
                    Front = 0,
                    Right = (uint)(xs[i] + 1),
                    Bottom = (uint)(ys[i] + 1),
                    Back = 1,
                };
                Context_CopySubresourceRegion(_ctx, _probeTex, 0, (uint)i, 0, 0, s.TexBgra, 0, &box);
            }

            if (Failed(Context_Map(_ctx, _probeTex, 0, D3D11_MAP_READ, 0, out D3D11_MAPPED_SUBRESOURCE map)))
                return false;

            byte* p = (byte*)map.pData;
            for (int i = 0; i < 8; i++)
            {
                byte* px = p + i * 4;
                if (px[0] > 4 || px[1] > 4 || px[2] > 4)
                    qLit[i / 2] = true;
            }
            Context_Unmap(_ctx, _probeTex, 0);
        }
        else if (s.CpuMirror is not null)
        {
            for (int i = 0; i < 8; i++)
            {
                int off = ys[i] * s.CpuStride + xs[i] * 4;
                if (s.CpuMirror[off] > 4 || s.CpuMirror[off + 1] > 4 || s.CpuMirror[off + 2] > 4)
                    qLit[i / 2] = true;
            }
        }
        else
        {
            return false;
        }

        // Reject full-black frames AND L-shaped transitional frames (old small desktop in TL, black in TR/BL/BR).
        if (!qLit[0] && !qLit[1] && !qLit[2] && !qLit[3])
            return true;
        if (qLit[0] && (!qLit[1] || !qLit[2] || !qLit[3]))
            return true;

        return false;
    }

    internal bool EnsureCpuMirrorLocked(GfxSurface s, HvRdpRect needRect, bool syncExisting)
    {
        if (s.CpuMirror is null)
        {
            s.CpuStride = s.Width * 4;
            s.CpuMirror = new byte[s.CpuStride * s.Height];
        }

        if (!_isHardwareD3D11 || !syncExisting || !s.GpuAheadValid)
            return true;

        HvRdpRect ov = needRect.Intersect(s.GpuAheadBox);
        if (!ov.IsEmpty)
        {
            if (!ReadbackRectToCpuLocked(s, ov))
                return false;
            if (ov.Contains(s.GpuAheadBox))
                s.GpuAheadValid = false;
        }

        return true;
    }

    internal bool ReadbackRectToCpuLocked(GfxSurface s, HvRdpRect rect)
    {
        if (!_isHardwareD3D11)
            return s.CpuMirror is not null;
        if (s.CpuMirror is null || s.TexBgra == null)
            return false;

        if (!CheckedRect.TryClamp(rect.Left, rect.Top, rect.Right, rect.Bottom, s.Width, s.Height, out HvRdpRect r))
            return true;

        int rw = r.Width;
        int rh = r.Height;
        if (!EnsureStagingLocked(rw, rh))
            return false;

        D3D11_BOX box = new()
        {
            Left = (uint)r.Left,
            Top = (uint)r.Top,
            Front = 0,
            Right = (uint)r.Right,
            Bottom = (uint)r.Bottom,
            Back = 1,
        };
        Context_CopySubresourceRegion(_ctx, _stagingTex, 0, 0, 0, 0, s.TexBgra, 0, &box);

        if (Failed(Context_Map(_ctx, _stagingTex, 0, D3D11_MAP_READ, 0, out D3D11_MAPPED_SUBRESOURCE map)))
            return false;

        byte* sp = (byte*)map.pData;
        int rowBytes = rw * 4;
        fixed (byte* dstBase = s.CpuMirror)
        {
            for (int y = 0; y < rh; y++)
            {
                Buffer.MemoryCopy(
                    sp + (long)y * map.RowPitch,
                    dstBase + (long)(r.Top + y) * s.CpuStride + (long)r.Left * 4,
                    rowBytes,
                    rowBytes);
            }
        }

        Context_Unmap(_ctx, _stagingTex, 0);
        return true;
    }

    internal void UploadCpuRectLocked(GfxSurface s, HvRdpRect rect)
    {
        if (s.CpuMirror is null)
            return;
        if (!CheckedRect.TryClamp(rect.Left, rect.Top, rect.Right, rect.Bottom, s.Width, s.Height, out HvRdpRect r))
            return;

        if (s.PixelFormat == GfxSurfacePixelFormat.Xrgb8888)
            ForceOpaqueAlpha(s.CpuMirror, s.CpuStride, r);

        if (!_isHardwareD3D11 || s.TexBgra == null)
            return;

        D3D11_BOX box = new()
        {
            Left = (uint)r.Left,
            Top = (uint)r.Top,
            Front = 0,
            Right = (uint)r.Right,
            Bottom = (uint)r.Bottom,
            Back = 1,
        };

        fixed (byte* basePtr = s.CpuMirror)
        {
            byte* src = basePtr + (long)r.Top * s.CpuStride + (long)r.Left * 4;
            Context_UpdateSubresource(_ctx, s.TexBgra, 0, &box, src, (uint)s.CpuStride, 0);
        }
    }

    internal static void ForceOpaqueAlpha(byte[] buffer, int stride, HvRdpRect rect)
    {
        if (rect.IsEmpty)
            return;

        fixed (byte* basePtr = buffer)
        {
            int count = rect.Width;
            for (int y = rect.Top; y < rect.Bottom; y++)
            {
                uint* p32 = (uint*)(basePtr + (long)y * stride + (long)rect.Left * 4);
                int x = 0;
                if (((nuint)p32 & 7u) != 0 && x < count)
                    p32[x++] |= 0xFF000000u;

                ulong* p64 = (ulong*)(p32 + x);
                int pairs = (count - x) >> 1;
                for (int i = 0; i < pairs; i++)
                    p64[i] |= 0xFF000000FF000000UL;

                x += pairs << 1;
                if (x < count)
                    p32[x] |= 0xFF000000u;
            }
        }
    }
}

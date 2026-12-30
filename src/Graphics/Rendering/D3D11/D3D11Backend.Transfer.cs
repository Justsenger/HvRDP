using HvRDP.Codecs;
using HvRDP.Memory;
using static HvRDP.Graphics.D3D11ComInterop;

namespace HvRDP.Graphics;

internal sealed unsafe partial class D3D11Backend
{
    internal int HardwareReadbackCount { get; private set; }

    internal bool SurfaceLooksTransitionalBlackLocked(GfxSurface s)
    {
        if (s.Width < 8 || s.Height < 8 || s.Width > HvRdpLimits.MaxSurfaceDimension ||
            s.Height > HvRdpLimits.MaxSurfaceDimension)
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
        qLit.Clear();

        if (_isHardwareD3D11 && (s.CpuMirror is null || s.GpuAheadValid))
        {
            FlushUploadsLocked();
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
                {
                    SafeRelease(ref _probeTex);
                    return false;
                }
            }

            if (_probeTex == s.TexBgra)
                return false;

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

            try
            {
                if (!CanReadMappedRows(map, 32, 1))
                    return false;
                for (int i = 0; i < 8; i++)
                {
                    byte* px = (byte*)map.pData + i * 4;
                    if (px[0] > 4 || px[1] > 4 || px[2] > 4)
                        qLit[i / 2] = true;
                }
            }
            finally
            {
                Context_Unmap(_ctx, _probeTex, 0);
            }
        }
        else if (s.CpuMirror is not null)
        {
            if (!CheckedRect.TryComputeBufferWindow(0, 0, s.Width, s.Height, s.CpuStride,
                s.CpuMirror.Length, out _, out _))
                return false;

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

    // A fresh texture and a fresh mirror have the same opaque black background.
    // Never fabricate a background for an existing hardware video surface.
    internal bool CanWriteMirrorLocked(GfxSurface dst) =>
        !dst.GpuAheadValid && (dst.CpuMirror is not null ||
            (!dst.HasContent && EnsureCpuMirrorLocked(dst, default, syncExisting: false)));

    // Source and destination are either disjoint or separated by a snapshot.
    // Slice each row before entering the unaligned SIMD path.
    internal static void CopyPixelRows(ReadOnlySpan<byte> source, int srcStride, Span<byte> destination,
        int dstStride, int width, int height, bool opaque = false)
    {
        int bytes = width * 4;
        if (bytes == srcStride && bytes == dstStride)
        {
            bytes *= height;
            height = 1;
        }
        for (int y = 0; y < height; y++)
        {
            var src = source.Slice(y * srcStride, bytes);
            var dst = destination.Slice(y * dstStride, bytes);
            if (!opaque) src.CopyTo(dst);
            else
            {
                fixed (byte* input = src, output = dst)
                    FrameCompositor.CopyOpaque(input, output, bytes);
            }
        }
    }

    internal bool EnsureCpuMirrorLocked(GfxSurface s, HvRdpRect needRect, bool syncExisting)
    {
        if (s.CpuMirror is null)
        {
            if (!CheckedRect.TryValidateSurface(s.Width, s.Height, HvRdpLimits.MaxFrameBufferBytes,
                out int stride, out int bytes))
                return false;
            s.CpuStride = stride;
            s.CpuMirror = GC.AllocateUninitializedArray<byte>(bytes);
            // Match the opaque black clear in CreateTexture even for untouched pixels.
            System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(s.CpuMirror).Fill(0xff000000u);
        }
        else if (!CheckedRect.TryComputeBufferWindow(0, 0, s.Width, s.Height, s.CpuStride,
            s.CpuMirror.Length, out _, out _))
            return false;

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

    internal static bool CanReadMappedRows(in D3D11_MAPPED_SUBRESOURCE map, int rowBytes, int rows)
    {
        if (map.pData == null || rowBytes <= 0 || rows <= 0 || map.RowPitch < (uint)rowBytes)
            return false;
        ulong lastByte = (ulong)(rows - 1) * map.RowPitch + (uint)rowBytes - 1;
        return lastByte <= nuint.MaxValue - (nuint)map.pData;
    }

    internal bool ReadbackRectToCpuLocked(GfxSurface s, HvRdpRect rect)
    {
        FlushUploadsLocked();
        if (!_isHardwareD3D11)
            return s.CpuMirror is not null;
        if (s.CpuMirror is null || s.TexBgra == null)
            return false;

        if (!CheckedRect.TryClamp(rect.Left, rect.Top, rect.Right, rect.Bottom, s.Width, s.Height, out HvRdpRect r))
            return true;

        int rw = r.Width;
        int rh = r.Height;
        if (!CheckedRect.TryComputeBufferWindow(r.Left, r.Top, rw, rh, s.CpuStride, s.CpuMirror.Length,
            out int start, out int rowBytes) || _stagingTex == s.TexBgra || !EnsureStagingLocked(rw, rh))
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

        HardwareReadbackCount++;
        if (Failed(Context_Map(_ctx, _stagingTex, 0, D3D11_MAP_READ, 0, out D3D11_MAPPED_SUBRESOURCE map)))
            return false;

        try
        {
            if (!CanReadMappedRows(map, rowBytes, rh))
                return false;

            fixed (byte* dstBase = s.CpuMirror)
            {
                for (int y = 0; y < rh; y++)
                {
                    byte* source = (byte*)map.pData + (long)y * map.RowPitch;
                    byte* target = dstBase + start + (long)y * s.CpuStride;
                    if (s.PixelFormat == GfxSurfacePixelFormat.Xrgb8888)
                        FrameCompositor.CopyOpaque(source, target, rowBytes);
                    else
                        Buffer.MemoryCopy(source, target, rowBytes, rowBytes);
                }
            }
            return true;
        }
        finally
        {
            Context_Unmap(_ctx, _stagingTex, 0);
        }
    }

    internal static void ForceOpaqueAlpha(byte[] buffer, int stride, HvRdpRect rect)
    {
        if (rect.IsEmpty || rect.Left < 0 || rect.Top < 0 ||
            !CheckedRect.TryComputeBufferWindow(rect.Left, rect.Top, rect.Width, rect.Height,
                stride, buffer.Length, out _, out _))
            return;

        fixed (byte* basePtr = buffer)
        {
            int bytes = rect.Width * 4;
            byte* row = basePtr + (long)rect.Top * stride + rect.Left * 4;
            // Reuse the unaligned Vector256/Vector128 copy with identical input
            // and output. The scalar tail never crosses the rectangle edge.
            if (bytes == stride)
                FrameCompositor.CopyOpaque(row, row, bytes * rect.Height);
            else
                for (int y = 0; y < rect.Height; y++, row += stride)
                    FrameCompositor.CopyOpaque(row, row, bytes);
        }
    }
}

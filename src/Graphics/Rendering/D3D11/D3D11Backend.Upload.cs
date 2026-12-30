using System.Buffers;
using System.Runtime.InteropServices;
using HvRDP.Codecs;
using static HvRDP.Graphics.D3D11ComInterop;

namespace HvRDP.Graphics;

internal sealed unsafe partial class D3D11Backend
{
    private const int UploadMergeThreshold = 12;
    internal Action<GfxSurface>? TextureWriting;
    private readonly List<GfxSurface> _uploads = [];
    private readonly Region16 _uploadRegion = new();

    internal void UploadCpuRectLocked(GfxSurface s, HvRdpRect rect, bool defer = false)
    {
        if (s.CpuMirror is null ||
            !CheckedRect.TryClamp(rect.Left, rect.Top, rect.Right, rect.Bottom, s.Width, s.Height, out var r) ||
            !CheckedRect.TryComputeBufferWindow(r.Left, r.Top, r.Width, r.Height, s.CpuStride,
                s.CpuMirror.Length, out _, out _))
            return;

        if (!_isHardwareD3D11 || s.TexBgra == null)
        {
            if (s.CpuMirrorNeedsAlphaFix)
                ForceOpaqueAlpha(s.CpuMirror, s.CpuStride, r);
            return;
        }

        if (s.GpuAheadValid && r.Contains(s.GpuAheadBox)) s.GpuAheadValid = false;
        var pending = s.PendingUpload ??= new();
        if (pending.Count == 0)
        {
            _uploads.Add(s);
            pending.Add(r);
        }
        else if (r.Contains(pending[^1]))
            pending[^1] = r;
        else if (!pending[^1].Contains(r))
            pending.Add(r);
        if (!defer) FlushUploadsLocked();
    }

    internal void UploadRegion16Locked(GfxSurface s, Region16 region, bool defer)
    {
        foreach (var rect in region.Rectangles)
        {
            UploadCpuRectLocked(s, rect, defer: true);
            s.RecordDirty(rect);
        }
        if (!defer) FlushUploadsLocked();
    }

    internal void DiscardUploadsLocked() => _uploads.Clear();

    internal void DiscardUploadLocked(GfxSurface s) => _uploads.Remove(s);

    // Called under the pipeline lock before any texture access. A deleted
    // surface drops its region and never contributes writes to a replacement.
    internal void FlushUploadsLocked()
    {
        if (_uploads.Count == 0) return;
        Span<HvRdpRect> clusters = stackalloc HvRdpRect[4];
        foreach (var s in _uploads)
        {
            if (s.PendingUpload is not { Count: > 0 } pending) continue;
            _uploadRegion.SetUnion(CollectionsMarshal.AsSpan(pending));
            if (UseUploadBounds(_uploadRegion, s.GpuAheadValid))
                _uploadRegion.SetRect(_uploadRegion.Extents);
            TextureWriting?.Invoke(s);
            if (!s.GpuAheadValid && _uploadRegion.Count > UploadMergeThreshold && TryCluster(_uploadRegion.Rectangles, clusters))
                UploadDefault(s, clusters);
            else
                UploadDefault(s, _uploadRegion.Rectangles);
            s.CpuMirrorNeedsAlphaFix = false;
            pending.Clear();
        }
        _uploads.Clear();
    }

    // Only a complete mirror can supply the gaps between dirty rectangles.
    // Region16 has already removed overlaps, so each pixel counts once.
    internal static bool UseUploadBounds(Region16 region, bool gpuAhead)
    {
        if (gpuAhead || region.Count <= UploadMergeThreshold) return false;
        long area = 0;
        foreach (var r in region.Rectangles)
            area += (long)r.Width * r.Height;
        var bounds = region.Extents;
        return (long)bounds.Width * bounds.Height <= area + (area >> 4);
    }

    // Retain the four cheapest bounding boxes as the Y-X bands arrive.
    // Keep exact uploads if the four boxes would add more than 6.25% extra pixels.
    internal static bool TryCluster(ReadOnlySpan<HvRdpRect> rects, Span<HvRdpRect> boxes)
    {
        static long Area(HvRdpRect r) => (long)r.Width * r.Height;
        if (rects.Length <= UploadMergeThreshold || boxes.Length != 4) return false;
        rects[..4].CopyTo(boxes);
        long area = 0, excess = 0;
        foreach (var rect in rects) area += Area(rect);
        foreach (var next in rects[4..])
        {
            int left = 0, right = 4;
            long cost = long.MaxValue;
            HvRdpRect best = default;
            for (int i = 0; i < 4; i++)
            for (int j = i + 1; j <= 4; j++)
            {
                var a = boxes[i];
                var b = j == 4 ? next : boxes[j];
                var merged = a.UnionBounds(b);
                long delta = Area(merged) - Area(a) - Area(b);
                if (delta >= cost) continue;
                left = i;
                right = j;
                cost = delta;
                best = merged;
            }
            boxes[left] = best;
            if (right != 4) boxes[right] = next;
            excess += cost;
        }
        return excess <= (area >> 4);
    }

    // A CPU cache entry may be replayed onto a hardware-only video surface.
    // Upload just the clipped rows, keeping the cache reusable for ARGB targets.
    internal void UploadPixelsToTextureLocked(GfxSurface dst, int dx, int dy, int width, int height,
        byte[] pixels, int stride, bool sourceOpaque = false)
    {
        if (dst.TexBgra == null || !CheckedRect.TryValidate(dx, dy, width, height, dst.Width, dst.Height, out _) ||
            !CheckedRect.TryComputeBufferWindow(0, 0, width, height, stride, pixels.Length, out _, out int bytes))
            throw new HvRdpProtocolException(HvRdpErrorCode.CodecError, "Invalid cache upload.");

        byte[]? scratch = null;
        try
        {
            if (!sourceOpaque && dst.PixelFormat == GfxSurfacePixelFormat.Xrgb8888)
            {
                scratch = ArrayPool<byte>.Shared.Rent(bytes * height);
                CopyPixelRows(pixels, stride, scratch, bytes, width, height, opaque: true);
                pixels = scratch;
                stride = bytes;
            }
            D3D11_BOX box = new()
            {
                Left = (uint)dx, Top = (uint)dy, Right = (uint)(dx + width), Bottom = (uint)(dy + height), Back = 1,
            };
            fixed (byte* src = pixels)
                Context_UpdateSubresource(_ctx, dst.TexBgra, 0, &box, src, (uint)stride, 0);
        }
        finally
        {
            if (scratch is not null) ArrayPool<byte>.Shared.Return(scratch);
        }
    }

    private void UploadDefault(GfxSurface s, ReadOnlySpan<HvRdpRect> rects)
    {
        fixed (byte* pixels = s.CpuMirror)
        {
            foreach (var r in rects)
            {
                if (s.CpuMirrorNeedsAlphaFix)
                    ForceOpaqueAlpha(s.CpuMirror!, s.CpuStride, r);
                D3D11_BOX box = new()
                {
                    Left = (uint)r.Left, Top = (uint)r.Top, Right = (uint)r.Right, Bottom = (uint)r.Bottom, Back = 1,
                };
                byte* src = pixels + (long)r.Top * s.CpuStride + r.Left * 4;
                bool full = r.Width == s.Width && r.Height == s.Height;
                Context_UpdateSubresource(_ctx, s.TexBgra, 0, full ? null : &box, src, (uint)s.CpuStride, 0);
            }
        }
    }
}

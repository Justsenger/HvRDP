using HvRDP.Codecs;
using static HvRDP.Graphics.D3D11ComInterop;

namespace HvRDP.Graphics;

internal sealed unsafe class GfxSurface : IDisposable
{
    private const int FrameDirtyCap = 64;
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
    internal bool CpuMirrorNeedsAlphaFix;
    public int CpuStride;
    internal List<HvRdpRect>? PendingUpload;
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

    // Check on a fresh destination before allocating a full-size CPU mirror.
    internal bool HasCopyDestination(ReadOnlySpan<(int X, int Y)> points)
    {
        foreach (var (x, y) in points)
            if ((uint)x < (uint)Width && (uint)y < (uint)Height) return true;
        return false;
    }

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
        PendingUpload = null;
        CpuMirror = null;
        CpuStride = 0;
        SharedV1Stream = null;
        HasContent = false;
        GpuAheadValid = false;
        GpuAheadBox = default;
        Array.Clear(FrameDirty);
        FrameDirtyCount = 0;
        FrameDirtyFull = false;
        PaintMinX = PaintMinY = int.MaxValue;
        PaintMaxX = PaintMaxY = 0;
    }
}

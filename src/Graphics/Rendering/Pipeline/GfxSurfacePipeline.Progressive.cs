using HvRDP.Codecs;

namespace HvRDP.Graphics;

internal sealed partial class GfxSurfacePipeline
{
    private void DecodeProgressive(ProgressiveDecoder decoder, ushort id, uint contextId,
        ReadOnlySpan<byte> data, HvRdpRect dest)
    {
        GfxSurface surface;
        int width, height, stride, length;
        uint frame;
        bool open, alpha;
        lock (_lock)
        {
            if (_disposed || _store.FindSurfaceLocked(id) is not { } s ||
                dest.Left >= s.Width || dest.Top >= s.Height ||
                !_backend.EnsureCpuMirrorLocked(s, new(0, 0, s.Width, s.Height), syncExisting: true) ||
                s.CpuMirror == null) return;

            surface = s;
            width = s.Width;
            height = s.Height;
            stride = s.CpuStride;
            length = s.CpuMirror.Length;
            alpha = s.PixelFormat == GfxSurfacePixelFormat.Argb8888;
            frame = _activeFrameId;
            open = _inFrame;
        }

        // The receive thread owns the command stream. No surface storage is
        // touched while the previous texture is available to the presenter.
        if (!decoder.Prepare(id, frame, data, length, stride, width, height, dest.Left, dest.Top, contextId))
            return;

        lock (_lock)
        {
            if (_disposed || _activeFrameId != frame || open != _inFrame ||
                !ReferenceEquals(_store.FindSurfaceLocked(id), surface) || surface.CpuMirror == null ||
                surface.Width != width || surface.Height != height || surface.CpuStride != stride)
            {
                decoder.Cancel();
                return;
            }

            if (!decoder.Commit(surface.CpuMirror, alpha, _invalid)) return;
            _backend.UploadRegion16Locked(surface, _invalid, _inFrame);
            if (decoder.LastFrameWasUpgradeOnly) _frameHasProgressiveUpgrade = true;
            else _frameHasNewContent = true;
        }
    }
}

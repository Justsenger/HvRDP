namespace HvRDP.Codecs;

/// <summary>
/// Overflow-safe 64-bit checked geometry, stride, and buffer bounds validator,
/// paired with a Y-X banded non-overlapping <see cref="Region16"/> set.
/// </summary>
internal static class CheckedRect
{
    public static bool TryValidateSurface(int width, int height, int maxBytes, out int stride, out int totalBytes)
    {
        stride = 0;
        totalBytes = 0;
        if (width <= 0 || height <= 0 || width > HvRdpLimits.MaxSurfaceDimension || height > HvRdpLimits.MaxSurfaceDimension)
            return false;
        if (maxBytes <= 0)
            return false;

        ulong rowBytes = (ulong)(uint)width * 4UL;
        ulong bytes = rowBytes * (ulong)(uint)height;
        if (rowBytes > int.MaxValue || bytes > (ulong)(uint)maxBytes || bytes > int.MaxValue)
            return false;

        stride = (int)rowBytes;
        totalBytes = (int)bytes;
        return true;
    }

    public static bool TryValidate(int x, int y, int width, int height, int surfaceWidth, int surfaceHeight, out HvRdpRect rect)
    {
        rect = default;
        if (x < 0 || y < 0 || width <= 0 || height <= 0 || surfaceWidth <= 0 || surfaceHeight <= 0)
            return false;
        if (surfaceWidth > HvRdpLimits.MaxSurfaceDimension || surfaceHeight > HvRdpLimits.MaxSurfaceDimension)
            return false;

        ulong right = (ulong)(uint)x + (ulong)(uint)width;
        ulong bottom = (ulong)(uint)y + (ulong)(uint)height;
        if (right > (ulong)(uint)surfaceWidth || bottom > (ulong)(uint)surfaceHeight)
            return false;

        rect = new HvRdpRect(x, y, (int)right, (int)bottom);
        return true;
    }

    public static bool TryValidateBounds(int left, int top, int right, int bottom, int surfaceWidth, int surfaceHeight, out HvRdpRect rect)
    {
        rect = default;
        if (left < 0 || top < 0 || right <= left || bottom <= top || surfaceWidth <= 0 || surfaceHeight <= 0)
            return false;
        if (surfaceWidth > HvRdpLimits.MaxSurfaceDimension || surfaceHeight > HvRdpLimits.MaxSurfaceDimension)
            return false;
        if (right > surfaceWidth || bottom > surfaceHeight)
            return false;

        rect = new HvRdpRect(left, top, right, bottom);
        return true;
    }

    public static bool TryClamp(int left, int top, int right, int bottom, int surfaceWidth, int surfaceHeight, out HvRdpRect rect)
    {
        rect = default;
        if (surfaceWidth <= 0 || surfaceHeight <= 0 ||
            surfaceWidth > HvRdpLimits.MaxSurfaceDimension || surfaceHeight > HvRdpLimits.MaxSurfaceDimension)
        {
            return false;
        }

        int l = Math.Clamp(left, 0, surfaceWidth);
        int t = Math.Clamp(top, 0, surfaceHeight);
        int r = Math.Clamp(right, l, surfaceWidth);
        int b = Math.Clamp(bottom, t, surfaceHeight);
        if (r <= l || b <= t)
            return false;

        rect = new HvRdpRect(l, t, r, b);
        return true;
    }

    public static bool TryComputeBufferWindow(
        int x,
        int y,
        int width,
        int height,
        int stride,
        int bufferLength,
        out int startOffset,
        out int rowBytes)
    {
        startOffset = 0;
        rowBytes = 0;
        if (x < 0 || y < 0 || width <= 0 || height <= 0 || stride <= 0 || bufferLength <= 0)
            return false;

        ulong rb = (ulong)(uint)width * 4UL;
        ulong xOff = (ulong)(uint)x * 4UL;
        if (xOff + rb > (ulong)(uint)stride || rb > int.MaxValue)
            return false;

        ulong firstRow = (ulong)(uint)y * (ulong)(uint)stride + xOff;
        ulong lastRowEnd = ((ulong)(uint)y + (ulong)(uint)height - 1UL) * (ulong)(uint)stride + xOff + rb;
        if (firstRow > int.MaxValue || lastRowEnd > (ulong)(uint)bufferLength)
            return false;

        startOffset = (int)firstRow;
        rowBytes = (int)rb;
        return true;
    }

    public static bool TryGetRowSpan(
        Span<byte> buffer,
        int stride,
        int x,
        int y,
        int pixelCount,
        out Span<byte> row)
    {
        row = default;
        if (!TryComputeBufferWindow(x, y, pixelCount, 1, stride, buffer.Length, out int offset, out int rowBytes))
            return false;

        row = buffer.Slice(offset, rowBytes);
        return true;
    }

    public static bool TryGetRowSpan(
        ReadOnlySpan<byte> buffer,
        int stride,
        int x,
        int y,
        int pixelCount,
        out ReadOnlySpan<byte> row)
    {
        row = default;
        if (!TryComputeBufferWindow(x, y, pixelCount, 1, stride, buffer.Length, out int offset, out int rowBytes))
            return false;

        row = buffer.Slice(offset, rowBytes);
        return true;
    }
}

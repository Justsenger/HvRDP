namespace HvRDP.Protocol;

internal interface IFastPathUpdateSink
{
    void ResetFrame() { }
    void OnPointerHidden();
    void OnPointerDefault();
    void OnPointerPosition(int x, int y);
    void OnPointerShape(DecodedPointerImage image);
    void OnSurfaceFrameMarker(bool isBegin, uint frameId);
    void OnSurfaceBits(in SurfaceBitsCommand command);
    void OnSurfaceBatchEnd() { }
    void OnLegacyBitmapUpdate(ReadOnlySpan<LegacyBitmapRectUpdate> rectangles);
}

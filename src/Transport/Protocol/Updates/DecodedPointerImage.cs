namespace HvRDP.Protocol;

internal readonly record struct DecodedPointerImage(int Width, int Height, int HotX, int HotY, byte[] BgraPixels);

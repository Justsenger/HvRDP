namespace HvRDP;

public sealed partial class HvRdpSession
{
    // Retain the original nested name for friend assemblies.
    internal sealed class TransportReadBuffer : Transport.TransportReadBuffer;
}

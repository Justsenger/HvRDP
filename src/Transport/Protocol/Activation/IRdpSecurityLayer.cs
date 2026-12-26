namespace HvRDP.Protocol;

/// <summary>
/// Pluggable Standard RDP Security hook (used only when inner X.224 selected <c>PROTOCOL_RDP</c>, e.g. Linux <c>xrdp</c>).
/// When <c>null</c> (<c>HYBRID</c> / <c>SSL</c>), zero inner RC4/MAC headers are emitted after <c>Client Info PDU</c>.
/// </summary>
internal interface IRdpSecurityLayer
{
    bool IsEncrypted { get; }
    bool UseSaltedChecksum { get; }
    byte[] WrapSlowPathPayload(ushort secFlags, ReadOnlySpan<byte> clearPayload);
    bool TryUnwrapSlowPathPayload(ref ReadOnlySpan<byte> payload, bool expectSecurityHeader, out ushort secFlags);
    byte[] WrapFastPathInput(byte numEvents, ReadOnlySpan<byte> clearEvents);

    int WrapFastPathInput(byte numEvents, ReadOnlySpan<byte> clearEvents, Span<byte> destination)
    {
        var packet = WrapFastPathInput(numEvents, clearEvents);
        packet.CopyTo(destination);
        return packet.Length;
    }

    int WrapSlowPathPayload(ushort flags, ReadOnlySpan<byte> payload, Span<byte> destination)
    {
        var packet = WrapSlowPathPayload(flags, payload);
        packet.CopyTo(destination);
        return packet.Length;
    }
    bool TryUnwrapFastPathOutput(byte encryptionFlags, ref ReadOnlySpan<byte> payload);

    // The single inbound reader consumes these slices before reading another packet.
    bool TryReadFastPath(byte flags, ref ReadOnlyMemory<byte> packet)
    {
        var bytes = packet.Span;
        if (!TryUnwrapFastPathOutput(flags, ref bytes)) return false;
        packet = bytes.ToArray();
        return true;
    }

    bool TryReadSlowSpan(ref ReadOnlySpan<byte> packet, bool expectHeader, out ushort flags)
        => TryUnwrapSlowPathPayload(ref packet, expectHeader, out flags);

    bool TryReadSlowPath(ref ReadOnlyMemory<byte> packet, bool expectHeader, out ushort flags)
    {
        var bytes = packet.Span;
        if (!TryUnwrapSlowPathPayload(ref bytes, expectHeader, out flags)) return false;
        packet = bytes.ToArray();
        return true;
    }
}

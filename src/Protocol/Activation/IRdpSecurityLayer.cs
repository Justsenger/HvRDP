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
    bool TryUnwrapFastPathOutput(byte encryptionFlags, ref ReadOnlySpan<byte> payload);
}

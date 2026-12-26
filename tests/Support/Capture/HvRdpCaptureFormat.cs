using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace HvRDP.Tests;

/// <summary>
/// Zero-reflection binary container (<c>.hvcap</c>) for deterministic PDU stream recordings and SHA-256 frame digests.
/// </summary>
internal static class HvRdpCaptureFormat
{
    private static ReadOnlySpan<byte> Magic => "HVCAP001"u8;
    private const int MaxDescriptionBytes = 65536;
    private const int MaxTagBytes = 1024;
    private const int MaxRecordCount = 1_000_000;

    public const byte RecordKindPacket = 1;
    public const byte RecordKindFrameHash = 2;

    public sealed record PacketRecord(
        HvRdpPacketDirection Direction,
        HvRdpPacketLayer Layer,
        string Tag,
        byte[] Payload);

    public sealed record FrameHashRecord(
        long Sequence,
        int Width,
        int Height,
        byte[] Sha256);

    public sealed record CaptureDocument(
        string Description,
        int InitialWidth,
        int InitialHeight,
        bool EnhancedMode,
        IReadOnlyList<PacketRecord> Packets,
        IReadOnlyList<FrameHashRecord> FrameHashes);

    public static byte[] ComputeBgraSha256(ReadOnlySpan<byte> bgraPixels)
        => SHA256.HashData(bgraPixels);

    public static void Write(Stream output, CaptureDocument doc)
    {
        if (Encoding.UTF8.GetByteCount(doc.Description) > MaxDescriptionBytes ||
            doc.Packets.Count > MaxRecordCount || doc.FrameHashes.Count > MaxRecordCount)
            throw new ArgumentException("Capture metadata exceeds the reader limits.", nameof(doc));
        foreach (var pkt in doc.Packets)
            if (Encoding.UTF8.GetByteCount(pkt.Tag) > MaxTagBytes || pkt.Payload.Length > HvRdpLimits.MaxZgfxOutputBytes)
                throw new ArgumentException("Packet exceeds the reader limits.", nameof(doc));
        foreach (var fh in doc.FrameHashes)
            if (fh.Sha256.Length != 32)
                throw new ArgumentException("SHA-256 hash must be 32 bytes.", nameof(doc));

        output.Write(Magic);
        byte[] descBytes = Encoding.UTF8.GetBytes(doc.Description);
        Span<byte> header = stackalloc byte[13];
        BinaryPrimitives.WriteInt32LittleEndian(header[0..4], doc.InitialWidth);
        BinaryPrimitives.WriteInt32LittleEndian(header[4..8], doc.InitialHeight);
        header[8] = doc.EnhancedMode ? (byte)1 : (byte)0;
        BinaryPrimitives.WriteInt32LittleEndian(header[9..13], descBytes.Length);
        output.Write(header);
        output.Write(descBytes);

        Span<byte> counts = stackalloc byte[8];
        BinaryPrimitives.WriteInt32LittleEndian(counts[0..4], doc.Packets.Count);
        BinaryPrimitives.WriteInt32LittleEndian(counts[4..8], doc.FrameHashes.Count);
        output.Write(counts);

        Span<byte> pktHdr = stackalloc byte[11];
        foreach (var pkt in doc.Packets)
        {
            byte[] tagBytes = Encoding.UTF8.GetBytes(pkt.Tag);
            pktHdr[0] = RecordKindPacket;
            pktHdr[1] = (byte)pkt.Direction;
            pktHdr[2] = (byte)pkt.Layer;
            BinaryPrimitives.WriteInt32LittleEndian(pktHdr[3..7], tagBytes.Length);
            BinaryPrimitives.WriteInt32LittleEndian(pktHdr[7..11], pkt.Payload.Length);
            output.Write(pktHdr);
            output.Write(tagBytes);
            output.Write(pkt.Payload);
        }

        Span<byte> frameHdr = stackalloc byte[17];
        foreach (var fh in doc.FrameHashes)
        {
            frameHdr[0] = RecordKindFrameHash;
            BinaryPrimitives.WriteInt64LittleEndian(frameHdr[1..9], fh.Sequence);
            BinaryPrimitives.WriteInt32LittleEndian(frameHdr[9..13], fh.Width);
            BinaryPrimitives.WriteInt32LittleEndian(frameHdr[13..17], fh.Height);
            output.Write(frameHdr);
            output.Write(fh.Sha256);
        }
    }

    public static CaptureDocument Read(Stream input)
    {
        Span<byte> magic = stackalloc byte[8];
        input.ReadExactly(magic);
        if (!magic.SequenceEqual(Magic))
            throw new InvalidDataException("Invalid .hvcap magic header.");

        Span<byte> header = stackalloc byte[13];
        input.ReadExactly(header);
        int width = BinaryPrimitives.ReadInt32LittleEndian(header[0..4]);
        int height = BinaryPrimitives.ReadInt32LittleEndian(header[4..8]);
        bool enhanced = header[8] != 0;
        int descLen = BinaryPrimitives.ReadInt32LittleEndian(header[9..13]);
        if (descLen is < 0 or > MaxDescriptionBytes)
            throw new InvalidDataException("Invalid description length.");

        byte[] descBytes = new byte[descLen];
        input.ReadExactly(descBytes);
        string description = Encoding.UTF8.GetString(descBytes);

        Span<byte> counts = stackalloc byte[8];
        input.ReadExactly(counts);
        int packetCount = BinaryPrimitives.ReadInt32LittleEndian(counts[0..4]);
        int frameCount = BinaryPrimitives.ReadInt32LittleEndian(counts[4..8]);
        if (packetCount is < 0 or > MaxRecordCount || frameCount is < 0 or > MaxRecordCount)
            throw new InvalidDataException("Invalid record counts.");

        var packets = new List<PacketRecord>(packetCount);
        Span<byte> pktHdr = stackalloc byte[11];
        for (int i = 0; i < packetCount; i++)
        {
            input.ReadExactly(pktHdr);
            if (pktHdr[0] != RecordKindPacket)
                throw new InvalidDataException("Unexpected record kind in packet table.");
            var dir = (HvRdpPacketDirection)pktHdr[1];
            var layer = (HvRdpPacketLayer)pktHdr[2];
            int tagLen = BinaryPrimitives.ReadInt32LittleEndian(pktHdr[3..7]);
            int payloadLen = BinaryPrimitives.ReadInt32LittleEndian(pktHdr[7..11]);
            if (tagLen is < 0 or > MaxTagBytes || payloadLen is < 0 or > HvRdpLimits.MaxZgfxOutputBytes)
                throw new InvalidDataException("Invalid packet lengths in .hvcap.");
            byte[] tagBytes = new byte[tagLen];
            input.ReadExactly(tagBytes);
            byte[] payload = new byte[payloadLen];
            input.ReadExactly(payload);
            packets.Add(new PacketRecord(dir, layer, Encoding.UTF8.GetString(tagBytes), payload));
        }

        var frames = new List<FrameHashRecord>(frameCount);
        Span<byte> frameHdr = stackalloc byte[17];
        for (int i = 0; i < frameCount; i++)
        {
            input.ReadExactly(frameHdr);
            if (frameHdr[0] != RecordKindFrameHash)
                throw new InvalidDataException("Unexpected record kind in frame hash table.");
            long seq = BinaryPrimitives.ReadInt64LittleEndian(frameHdr[1..9]);
            int fw = BinaryPrimitives.ReadInt32LittleEndian(frameHdr[9..13]);
            int fh = BinaryPrimitives.ReadInt32LittleEndian(frameHdr[13..17]);
            byte[] sha = new byte[32];
            input.ReadExactly(sha);
            frames.Add(new FrameHashRecord(seq, fw, fh, sha));
        }

        return new CaptureDocument(description, width, height, enhanced, packets, frames);
    }
}

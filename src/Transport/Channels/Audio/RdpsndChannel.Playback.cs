using System.Buffers.Binary;

namespace HvRDP.Channels;

internal sealed partial class RdpsndChannel
{
    private void HandleServerFormats(TransportContext ctx, Action<ReadOnlySpan<byte>> send, ReadOnlySpan<byte> body)
    {
        if (body.Length < 20)
            throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Truncated SNDC_FORMATS.");

        ushort numFormats = BinaryPrimitives.ReadUInt16LittleEndian(body[14..16]);
        // wVersion follows the one-byte cLastBlockConfirmed and precedes bPad.
        ushort serverVersion = BinaryPrimitives.ReadUInt16LittleEndian(body[17..19]);
        ReadOnlySpan<byte> cursor = body[20..];

        var supported = new List<NegotiatedWireAudioFormat>(Math.Min((int)numFormats, 32));
        for (int i = 0; i < numFormats; i++)
        {
            if (cursor.Length < 18)
                throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Truncated AUDIO_FORMAT in SNDC_FORMATS.");

            ushort tag = BinaryPrimitives.ReadUInt16LittleEndian(cursor[0..2]);
            ushort ch = BinaryPrimitives.ReadUInt16LittleEndian(cursor[2..4]);
            uint rate = BinaryPrimitives.ReadUInt32LittleEndian(cursor[4..8]);
            uint avgBytes = BinaryPrimitives.ReadUInt32LittleEndian(cursor[8..12]);
            ushort blockAlign = BinaryPrimitives.ReadUInt16LittleEndian(cursor[12..14]);
            ushort bits = BinaryPrimitives.ReadUInt16LittleEndian(cursor[14..16]);
            ushort cbSize = BinaryPrimitives.ReadUInt16LittleEndian(cursor[16..18]);
            if (18 + cbSize > cursor.Length)
                throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Truncated AUDIO_FORMAT extra data in SNDC_FORMATS.");

            cursor = cursor[(18 + cbSize)..];

            if (TryMapSupportedFormat(tag, ch, rate, avgBytes, blockAlign, bits, out NegotiatedWireAudioFormat mapped) &&
                supported.Count < 64)
            {
                supported.Add(mapped);
            }
        }

        byte[] replyFormats = BuildClientFormatsPdu(supported, Math.Min(serverVersion, (ushort)8));
        byte[]? qualityPdu = serverVersion >= ChannelVersionWin7 ? BuildQualityModePdu() : null;

        bool signal;
        lock (_gate)
        {
            ctx.ServerVersion = serverVersion;
            ctx.ClientFormats = supported.ToArray();
            ctx.Ready = ctx.ClientFormats.Length > 0;
            signal = UpdateAvailabilityLocked();
        }

        send(replyFormats);
        if (qualityPdu is not null)
            send(qualityPdu);

        if (signal)
            _signalDispatcher();
    }

    private static void HandleTraining(Action<ReadOnlySpan<byte>> send, ReadOnlySpan<byte> body)
    {
        if (body.Length < 4)
            throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Truncated SNDC_TRAINING.");

        ushort wTimeStamp = BinaryPrimitives.ReadUInt16LittleEndian(body[0..2]);
        ushort wPackSize = BinaryPrimitives.ReadUInt16LittleEndian(body[2..4]);

        Span<byte> confirm = stackalloc byte[8];
        confirm[0] = SndcTraining;
        confirm[1] = 0;
        BinaryPrimitives.WriteUInt16LittleEndian(confirm[2..4], 4);
        BinaryPrimitives.WriteUInt16LittleEndian(confirm[4..6], wTimeStamp);
        BinaryPrimitives.WriteUInt16LittleEndian(confirm[6..8], wPackSize);
        send(confirm);
    }

    private static void HandleWaveInfo(TransportContext ctx, ReadOnlySpan<byte> body, ushort bodySize)
    {
        if (body.Length < 12 || bodySize < 8)
            throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Truncated SNDC_WAVE WaveInfo PDU.");

        ushort ts = BinaryPrimitives.ReadUInt16LittleEndian(body[0..2]);
        ushort fmtNo = BinaryPrimitives.ReadUInt16LittleEndian(body[2..4]);
        byte blockNo = body[4];
        if (fmtNo >= ctx.ClientFormats.Length)
            throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, $"SNDC_WAVE format index {fmtNo} out of bounds ({ctx.ClientFormats.Length}).");

        ctx.PendingWaveTimestamp = ts;
        ctx.PendingFormatIndex = fmtNo;
        ctx.PendingBlockNo = blockNo;
        ctx.PendingWaveDataSize = bodySize - 8;
        body.Slice(8, 4).CopyTo(ctx.WavePrefix4);
        ctx.ExpectingWaveBody = true;
    }

    private void HandleWave2(TransportContext ctx, Action<ReadOnlySpan<byte>> send, ReadOnlySpan<byte> body)
    {
        if (body.Length < 12)
            throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, "Truncated SNDC_WAVE2.");

        ushort ts = BinaryPrimitives.ReadUInt16LittleEndian(body[0..2]);
        ushort fmtNo = BinaryPrimitives.ReadUInt16LittleEndian(body[2..4]);
        byte blockNo = body[4];
        uint audioTs = BinaryPrimitives.ReadUInt32LittleEndian(body[8..12]);
        if (fmtNo >= ctx.ClientFormats.Length)
            throw new HvRdpProtocolException(HvRdpErrorCode.ProtocolViolation, $"SNDC_WAVE2 format index {fmtNo} out of bounds ({ctx.ClientFormats.Length}).");

        HandleDecodedWaveSamples(ctx, send, fmtNo, ts, blockNo, body[12..], audioTs);
    }

    private void HandleDecodedWaveSamples(
        TransportContext ctx,
        Action<ReadOnlySpan<byte>> send,
        ushort formatIndex,
        ushort wireTimestamp,
        byte blockNo,
        ReadOnlySpan<byte> rawSamples,
        uint? audioTimestampMs = null)
    {
        if (rawSamples.Length > HvRdpLimits.MaxAudioPacketBytes)
            throw new HvRdpProtocolException(HvRdpErrorCode.QuotaExceeded, $"RDPSND wave sample size {rawSamples.Length} exceeds {HvRdpLimits.MaxAudioPacketBytes}.");

        // The server subtracts this exact 16-bit tick from GetTickCount. WAVE2 media time is separate.
        Span<byte> confirm = stackalloc byte[8];
        confirm[0] = SndcWaveConfirm;
        confirm[1] = 0;
        BinaryPrimitives.WriteUInt16LittleEndian(confirm[2..4], 4);
        BinaryPrimitives.WriteUInt16LittleEndian(confirm[4..6], wireTimestamp);
        confirm[6] = blockNo;
        confirm[7] = 0;
        send(confirm);

        if (rawSamples.IsEmpty)
            return;

        NegotiatedWireAudioFormat fmt = ctx.ClientFormats[formatIndex];
        if (fmt.BlockAlign <= 0 || rawSamples.Length % fmt.BlockAlign != 0)
            return;

        byte[] pcmOut;
        if (fmt.FormatTag == WaveFormatPcm && fmt.BitsPerSample == 8)
        {
            pcmOut = UpconvertUnsigned8ToSigned16Pcm(rawSamples);
        }
        else
        {
            pcmOut = rawSamples.ToArray();
        }

        if (pcmOut.Length > HvRdpLimits.MaxAudioPacketBytes)
            return;

        bool signal = false;
        lock (_gate)
        {
            if (ctx.IsDynamic && !ReferenceEquals(_activeDynamic?.Context, ctx))
                return;
            // Ignore static channel duplicates if dynamic channel is active.
            if (!ctx.IsDynamic && _activeDynamic is not null && _activeDynamic.Context.Ready)
                return;

            DropOldestAudioPacketsIfFullLocked(pcmOut.Length);

            long seq = ++_packetSequence;
            TimeSpan ts = TimeSpan.FromMilliseconds(UnwrapTimestamp(ctx, wireTimestamp, audioTimestampMs));
            var pkt = new HvRdpAudioPacket(fmt.PublicFormat, pcmOut, seq, ts);
            _pendingEvents.Enqueue(new PendingEvent(PendingEventKind.Audio, false, pkt));
            _queuedAudioPackets++;
            _queuedAudioBytes += pcmOut.Length;
            signal = true;
        }

        if (signal)
            _signalDispatcher();
    }

    public static byte[] UpconvertUnsigned8ToSigned16Pcm(ReadOnlySpan<byte> u8Samples)
    {
        byte[] s16 = new byte[u8Samples.Length * 2];
        Span<byte> dst = s16;
        for (int i = 0; i < u8Samples.Length; i++)
        {
            short sample = (short)((u8Samples[i] - 128) << 8);
            BinaryPrimitives.WriteInt16LittleEndian(dst.Slice(i * 2, 2), sample);
        }
        return s16;
    }

    public static bool TryMapSupportedFormat(
        ushort formatTag,
        ushort channels,
        uint sampleRate,
        uint avgBytesPerSec,
        ushort blockAlign,
        ushort bitsPerSample,
        out NegotiatedWireAudioFormat result)
    {
        result = default;
        if (channels is < 1 or > HvRdpLimits.MaxAudioChannels ||
            sampleRate < HvRdpLimits.MinAudioSampleRate ||
            sampleRate > HvRdpLimits.MaxAudioSampleRate)
        {
            return false;
        }

        if (formatTag == WaveFormatPcm && bitsPerSample is 16 or 8)
        {
            int expectedAlign = channels * (bitsPerSample / 8);
            if (blockAlign != expectedAlign)
                return false;

            result = new NegotiatedWireAudioFormat(
                formatTag,
                channels,
                sampleRate,
                avgBytesPerSec != 0 ? avgBytesPerSec : sampleRate * (uint)expectedAlign,
                blockAlign,
                bitsPerSample,
                new HvRdpAudioFormat(sampleRate, channels, HvRdpAudioSampleFormat.Signed16LittleEndian));
            return true;
        }

        if (formatTag == WaveFormatIeeeFloat && bitsPerSample == 32)
        {
            int expectedAlign = channels * 4;
            if (blockAlign != expectedAlign)
                return false;

            result = new NegotiatedWireAudioFormat(
                formatTag,
                channels,
                sampleRate,
                avgBytesPerSec != 0 ? avgBytesPerSec : sampleRate * (uint)expectedAlign,
                blockAlign,
                bitsPerSample,
                new HvRdpAudioFormat(sampleRate, channels, HvRdpAudioSampleFormat.Float32LittleEndian));
            return true;
        }

        return false;
    }
}

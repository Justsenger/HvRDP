using System.Buffers.Binary;
using HvRDP.Channels;

namespace HvRDP.Tests;

public sealed partial class ChannelAndCredSspTests
{
    [TestMethod]
    public void ReentrantFormatChangeDropsDequeuedAudioBeforeData()
    {
        var audio = new AudinChannel(() => { });
        var messages = new List<byte>();
        bool switchNow = false;
        var instance = audio.AcceptChannel(1, pdu =>
        {
            messages.Add(pdu[0]);
            if (switchNow && pdu[0] == AudinChannel.MsgSndinDataIncoming)
            {
                switchNow = false;
                audio.OnDataReceived([7, 1, 0, 0, 0]);
            }
        })!;
        instance.OnOpen();
        bool delivered = false;
        audio.AvailabilityChanged += _ => throw new InvalidOperationException();
        audio.AvailabilityChanged += ready => delivered = ready;
        instance.OnDataReceived(BuildAudinFormats((1, 1, 16000u, 2, 16), (1, 1, 48000u, 2, 16)));
        instance.OnDataReceived([3, 160, 0, 0, 0, 0, 0, 0, 0]);
        audio.DrainPendingEventsOutsideLocks();
        Assert.IsTrue(delivered);
        var original = audio.ActiveFormat!.Value;
        messages.Clear();
        switchNow = true;
        Assert.IsTrue(audio.SendAudio(original, new byte[4096]));
        CollectionAssert.AreEqual(new byte[] { 5, 7 }, messages);
        Assert.IsFalse(audio.SendAudio(original, new byte[2048]));
        Assert.IsTrue(audio.SendAudio(audio.ActiveFormat!.Value, new byte[2048]));
        CollectionAssert.AreEqual(new byte[] { 5, 7, 5, 6 }, messages);
        instance.OnClose();
    }

    [TestMethod]
    public async Task SingleInstanceReplacementAndConcurrentFragmentedSendsStayOrdered()
    {
        List<byte[]> sent = [];
        var mux = new StaticChannelMux((_, data) => { lock (sent) sent.Add(data[8..]); });
        var dvc = new DrdynvcMux(mux);
        mux.Register(dvc);
        mux.BindServerChannelIds([1004]);
        var audio = new AudinChannel(() => { });
        dvc.RegisterListener(audio);
        void Open(byte id)
        {
            dvc.OnDataReceived([0x10, id, .. "AUDIO_INPUT"u8, 0]);
            dvc.OnDataReceived([0x30, id, .. BuildAudinFormats((1, 1, 16000u, 2, 16))]);
            dvc.OnDataReceived([0x30, id, 3, 160, 0, 0, 0, 0, 0, 0, 0]);
            Assert.IsTrue(audio.IsAvailable);
        }
        Open(14);
        Open(16);
        dvc.OnDataReceived([0x40, 14]);
        Assert.IsTrue(audio.IsAvailable);
        Open(16);
        sent.Clear();
        var format = audio.ActiveFormat!.Value;
        using var barrier = new Barrier(2);
        Task Produce(byte value) => Task.Run(() =>
        {
            var data = Enumerable.Repeat(value, 4096).ToArray();
            Assert.IsTrue(barrier.SignalAndWait(TimeSpan.FromSeconds(3)));
            for (int i = 0; i < 8; i++)
                Assert.IsTrue(audio.SendAudio(format, data));
        });
        await Task.WhenAll(Produce(41), Produce(42)).WaitAsync(TimeSpan.FromSeconds(8));
        Assert.HasCount(64, sent);
        for (int i = 0; i < sent.Count; i += 4)
        {
            CollectionAssert.AreEqual(new byte[] { 0x30, 16, 5 }, sent[i]);
            Assert.AreEqual(2, sent[i + 1][0] >> 4);
            Assert.AreEqual((byte)6, sent[i + 1][4]);
            byte sample = sent[i + 1][5];
            Assert.IsTrue(sent[i + 2].Skip(2).All(b => b == sample));
            Assert.IsTrue(sent[i + 3].Skip(2).All(b => b == sample));
        }
        dvc.OnDataReceived([0x40, 16]);
        Assert.IsFalse(audio.IsAvailable);
    }

    [TestMethod]
    public void PlaybackVersionEightUsesUnalignedVersionAndSendsQualityMode()
    {
        var outbound = new List<byte[]>();
        var mux = CreateCapturingStaticMux("rdpsnd", outbound, out ushort id);
        var audio = new RdpsndChannel(mux, () => { });
        mux.Register(audio);
        mux.BindServerChannelIds([id]);
        byte[] formats = BuildSndcFormats(8, (1, 2, 48000, 4, 16));
        CollectionAssert.AreEqual(new byte[] { 0, 8, 0, 0 }, formats[20..24]);
        audio.OnDataReceived(formats);
        Assert.AreEqual(2, outbound.Count);
        Assert.AreEqual((byte)7, outbound[0][0]);
        CollectionAssert.AreEqual(new byte[] { 0, 8, 0, 0 }, outbound[0][20..24]);
        Assert.AreEqual(8, outbound[1].Length);
        Assert.AreEqual((byte)0x0C, outbound[1][0]);
    }

    [TestMethod]
    public void RdpsndAndAudinChannels_FormatConversionCrossThreadBarrierAndReentrantClose()
    {
        var outbound = new List<byte[]>();
        var mux = CreateCapturingStaticMux("rdpsnd", outbound, out ushort sndChId);
        var rdpsnd = new RdpsndChannel(mux, () => { });
        mux.Register(rdpsnd);
        mux.BindServerChannelIds([sndChId]);

        var audioPackets = new List<HvRdpAudioPacket>();
        var sndAvail = new List<bool>();
        rdpsnd.AvailabilityChanged += _ => throw new InvalidOperationException();
        rdpsnd.AudioReceived += _ => throw new InvalidOperationException();
        rdpsnd.AvailabilityChanged += a => sndAvail.Add(a);
        rdpsnd.AudioReceived += p => audioPackets.Add(p);

        // 1. Server sends SNDC_FORMATS offering S16LE 48kHz stereo, U8 22050Hz mono, F32LE 44100Hz mono, and unsupported 4000Hz
        rdpsnd.OnDataReceived(BuildSndcFormats(
            serverVersion: 6,
            (RdpsndChannel.WaveFormatPcm, 2, 48000u, 4, 16),
            (RdpsndChannel.WaveFormatPcm, 1, 22050u, 1, 8),
            (RdpsndChannel.WaveFormatIeeeFloat, 1, 44100u, 4, 32),
            (RdpsndChannel.WaveFormatPcm, 1, 4000u, 2, 16)));
        rdpsnd.DrainPendingEventsOutsideLocks();

        Assert.IsTrue(rdpsnd.IsAvailable);
        Assert.AreEqual(1, sndAvail.Count);
        Assert.IsTrue(sndAvail[0]);
        Assert.AreEqual(2, outbound.Count); // Client SNDC_FORMATS (3 formats) + SNDC_QUALITYMODE

        Assert.AreEqual(RdpsndChannel.TsCapsAlive, BinaryPrimitives.ReadUInt32LittleEndian(outbound[0].AsSpan(4)));
        foreach (uint volume in new uint[] { 0, uint.MaxValue, 0xFFFF })
            rdpsnd.OnDataReceived([RdpsndChannel.SndcSetVolume, 0, 4, 0, .. BitConverter.GetBytes(volume)]);
        // SNDC_TRAINING echo
        outbound.Clear();
        rdpsnd.OnDataReceived([RdpsndChannel.SndcTraining, 0, 4, 0, 0x34, 0x12, 0x00, 0x04]);
        Assert.AreEqual(1, outbound.Count);
        Assert.AreEqual(RdpsndChannel.SndcTraining, outbound[0][0]);

        // SNDC_WAVE2 on format #0 (48kHz S16LE stereo, 8 bytes)
        outbound.Clear();
        byte[] wave2 = new byte[4 + 12 + 8];
        wave2[0] = RdpsndChannel.SndcWave2;
        BinaryPrimitives.WriteUInt16LittleEndian(wave2.AsSpan(2, 2), 20);
        BinaryPrimitives.WriteUInt16LittleEndian(wave2.AsSpan(4, 2), 0x1122); // wTimeStamp
        BinaryPrimitives.WriteUInt16LittleEndian(wave2.AsSpan(6, 2), 0);      // format #0
        wave2[8] = 7;                                                         // cBlockNo
        for (int i = 0; i < 8; i++)
            wave2[16 + i] = (byte)(i + 1);
        rdpsnd.OnDataReceived(wave2);
        rdpsnd.DrainPendingEventsOutsideLocks();

        Assert.AreEqual(1, outbound.Count);
        Assert.AreEqual(RdpsndChannel.SndcWaveConfirm, outbound[0][0]);
        Assert.AreEqual(7, outbound[0][6]);
        Assert.AreEqual(1, audioPackets.Count);
        Assert.AreEqual(48000u, audioPackets[0].Format.SampleRate);
        Assert.AreEqual(8, audioPackets[0].PcmBytes.Length);

        // Legacy 2-part SNDC_WAVE on format #1 (22050Hz 8-bit unsigned mono -> 16-bit signed upconversion: {128, 255, 128, 255} -> {0x0000, 0x7F00, ...})
        byte[] waveInfo = new byte[16];
        waveInfo[0] = RdpsndChannel.SndcWave;
        BinaryPrimitives.WriteUInt16LittleEndian(waveInfo.AsSpan(2, 2), 8 + 4); // BodySize = 8 + 4 wave bytes
        BinaryPrimitives.WriteUInt16LittleEndian(waveInfo.AsSpan(4, 2), 0x2233);
        BinaryPrimitives.WriteUInt16LittleEndian(waveInfo.AsSpan(6, 2), 1); // format #1 (8-bit PCM)
        waveInfo[8] = 9;
        waveInfo[12] = 128;
        waveInfo[13] = 255;
        waveInfo[14] = 128;
        waveInfo[15] = 255;
        rdpsnd.OnDataReceived(waveInfo);
        rdpsnd.OnDataReceived([0, 0, 0, 0]); // 4-byte padded WaveData PDU
        rdpsnd.DrainPendingEventsOutsideLocks();

        Assert.AreEqual(2, audioPackets.Count);
        Assert.AreEqual(8, audioPackets[1].PcmBytes.Length);
        Assert.AreEqual((short)0, BinaryPrimitives.ReadInt16LittleEndian(audioPackets[1].PcmBytes.AsSpan(0, 2)));
        Assert.AreEqual((short)0x7F00, BinaryPrimitives.ReadInt16LittleEndian(audioPackets[1].PcmBytes.AsSpan(2, 2)));

        // 2. AudinChannel negotiation, format validation, cross-thread barrier, and re-entrant close
        var audinSent = new List<byte[]>();
        Action<ReadOnlySpan<byte>>? customHook = null;
        var audin = new AudinChannel(() => { });
        IDynamicChannelInstance audinInst = audin.AcceptChannel(12, pdu =>
        {
            customHook?.Invoke(pdu);
            audinSent.Add(pdu.ToArray());
        })!;
        audinInst.OnOpen();

        // Version 2 + Formats (F32LE 44100Hz mono) + Open(frames=441, initialFormat=0)
        audinInst.OnDataReceived([AudinChannel.MsgSndinVersion, 2, 0, 0, 0]);
        audinInst.OnDataReceived(BuildAudinFormats((RdpsndChannel.WaveFormatIeeeFloat, 1, 44100u, 4, 32)));
        audinInst.OnDataReceived([AudinChannel.MsgSndinOpen, 0xB9, 0x01, 0, 0, 0, 0, 0, 0]);
        audin.DrainPendingEventsOutsideLocks();

        Assert.IsTrue(audin.IsAvailable);
        var expectedFmt = new HvRdpAudioFormat(44100, 1, HvRdpAudioSampleFormat.Float32LittleEndian);
        Assert.AreEqual(expectedFmt, audin.ActiveFormat);

        // Misaligned F32LE byte count (6 bytes % 4 != 0) & mismatched format must fail
        Assert.IsFalse(audin.SendAudio(expectedFmt, new byte[6]));
        Assert.IsFalse(audin.SendAudio(new HvRdpAudioFormat(48000, 2, HvRdpAudioSampleFormat.Signed16LittleEndian), new byte[8]));

        audinSent.Clear();
        Assert.IsTrue(audin.SendAudio(expectedFmt, [0xAA, 1, 2, 3, 4, 5, 6, 0x55]));
        Assert.AreEqual(2, audinSent.Count); // MSG_SNDIN_DATA_INCOMING + MSG_SNDIN_DATA
        Assert.AreEqual(AudinChannel.MsgSndinDataIncoming, audinSent[0][0]);
        Assert.AreEqual(AudinChannel.MsgSndinData, audinSent[1][0]);

        // Cross-thread close barrier: OnClose on Thread B MUST block until in-flight send on Thread A exits!
        using var enteredSend = new ManualResetEventSlim(false);
        using var releaseSend = new ManualResetEventSlim(false);
        int closeCompleted = 0;
        int sendObservedCloseEarly = 0;

        customHook = pdu =>
        {
            if (pdu[0] == AudinChannel.MsgSndinDataIncoming)
            {
                enteredSend.Set();
                _ = releaseSend.Wait(3000);
                if (Volatile.Read(ref closeCompleted) != 0)
                    Interlocked.Exchange(ref sendObservedCloseEarly, 1);
            }
        };

        Task sendTask = Task.Run(() => audin.SendAudio(expectedFmt, new byte[8]));
        Assert.IsTrue(enteredSend.Wait(3000));

        Task closeTask = Task.Run(() =>
        {
            audinInst.OnClose();
            Interlocked.Exchange(ref closeCompleted, 1);
        });

        Thread.Sleep(40);
        Assert.AreEqual(0, Volatile.Read(ref closeCompleted), "Audin OnClose returned while send callback was still in flight!");
        releaseSend.Set();

        Task.WaitAll([sendTask, closeTask], 3000);
        Assert.AreEqual(1, Volatile.Read(ref closeCompleted));
        Assert.AreEqual(0, Volatile.Read(ref sendObservedCloseEarly));
        Assert.IsFalse(audin.IsAvailable);

        // Same-thread re-entrant OnClose inside sendCallback MUST NOT self-deadlock!
        int reentrantCalls = 0;
        bool armReentrantClose = false;
        audinInst = audin.AcceptChannel(13, pdu =>
        {
            if (armReentrantClose && pdu[0] == AudinChannel.MsgSndinDataIncoming)
            {
                reentrantCalls++;
                audin.OnClose();
            }
        })!;
        audinInst.OnOpen();
        audinInst.OnDataReceived(BuildAudinFormats((RdpsndChannel.WaveFormatPcm, 1, 16000u, 2, 16)));
        audinInst.OnDataReceived([AudinChannel.MsgSndinOpen, 160, 0, 0, 0, 0, 0, 0, 0]);
        var mono16k = new HvRdpAudioFormat(16000, 1, HvRdpAudioSampleFormat.Signed16LittleEndian);
        armReentrantClose = true;
        Assert.IsTrue(audin.SendAudio(mono16k, new byte[4]));
        Assert.AreEqual(1, reentrantCalls);
        Assert.IsFalse(audin.IsAvailable);
    }

    private static byte[] BuildSndcFormats(ushort serverVersion, params (ushort Tag, ushort Ch, uint Rate, ushort Align, ushort Bits)[] formats)
    {
        int bodySize = 20 + formats.Length * 18;
        byte[] pdu = new byte[4 + bodySize];
        pdu[0] = RdpsndChannel.SndcFormats;
        BinaryPrimitives.WriteUInt16LittleEndian(pdu.AsSpan(2, 2), (ushort)bodySize);
        BinaryPrimitives.WriteUInt16LittleEndian(pdu.AsSpan(18, 2), (ushort)formats.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(pdu.AsSpan(21, 2), serverVersion);

        int off = 24;
        foreach (var f in formats)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(pdu.AsSpan(off, 2), f.Tag);
            BinaryPrimitives.WriteUInt16LittleEndian(pdu.AsSpan(off + 2, 2), f.Ch);
            BinaryPrimitives.WriteUInt32LittleEndian(pdu.AsSpan(off + 4, 4), f.Rate);
            BinaryPrimitives.WriteUInt32LittleEndian(pdu.AsSpan(off + 8, 4), f.Rate * f.Align);
            BinaryPrimitives.WriteUInt16LittleEndian(pdu.AsSpan(off + 12, 2), f.Align);
            BinaryPrimitives.WriteUInt16LittleEndian(pdu.AsSpan(off + 14, 2), f.Bits);
            off += 18;
        }
        return pdu;
    }

    private static byte[] BuildAudinFormats(params (ushort Tag, ushort Ch, uint Rate, ushort Align, ushort Bits)[] formats)
    {
        byte[] pdu = new byte[1 + 8 + formats.Length * 18];
        pdu[0] = AudinChannel.MsgSndinFormats;
        BinaryPrimitives.WriteUInt32LittleEndian(pdu.AsSpan(1, 4), (uint)formats.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(pdu.AsSpan(5, 4), (uint)pdu.Length);

        int off = 9;
        foreach (var f in formats)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(pdu.AsSpan(off, 2), f.Tag);
            BinaryPrimitives.WriteUInt16LittleEndian(pdu.AsSpan(off + 2, 2), f.Ch);
            BinaryPrimitives.WriteUInt32LittleEndian(pdu.AsSpan(off + 4, 4), f.Rate);
            BinaryPrimitives.WriteUInt32LittleEndian(pdu.AsSpan(off + 8, 4), f.Rate * f.Align);
            BinaryPrimitives.WriteUInt16LittleEndian(pdu.AsSpan(off + 12, 2), f.Align);
            BinaryPrimitives.WriteUInt16LittleEndian(pdu.AsSpan(off + 14, 2), f.Bits);
            off += 18;
        }
        return pdu;
    }

    [TestMethod]
    public void RandomizedLongPlaybackClocksAndConfirmations()
    {
        var packets = new List<byte[]>();
        var mux = CreateCapturingStaticMux("rdpsnd", packets, out ushort id);
        var sound = new RdpsndChannel(mux, () => { });
        mux.Register(sound);
        mux.BindServerChannelIds([id]);
        long last = -1, expected = 60000;
        sound.AudioReceived += p => last = (long)p.Timestamp.TotalMilliseconds;
        sound.OnDataReceived(BuildSndcFormats(6, (1, 2, 48000, 4, 16)));
        var random = new Random(10586);
        for (int i = 0; i < 8192; ++i)
        {
            expected += random.Next(1, 245);
            ushort ts = unchecked((ushort)expected);
            byte block = unchecked((byte)i);
            sound.OnDataReceived([2, 0, 12, 0, (byte)ts, (byte)(ts >> 8), 0, 0, block, 0, 0, 0, 1, 2, 3, 4]);
            sound.OnDataReceived([0, 0, 0, 0]);
            sound.DrainPendingEventsOutsideLocks();
            Assert.AreEqual(expected, last);
            Assert.AreEqual(ts, BitConverter.ToUInt16(packets[^1], 4));
            Assert.AreEqual(block, packets[^1][6]);
        }
        mux.DisconnectAll();
    }

    [TestMethod]
    public void AudioTimestampWraparoundAndConfirmation()
    {
        var packets = new List<byte[]>();
        var mux = CreateCapturingStaticMux("rdpsnd", packets, out ushort id);
        var snd = new RdpsndChannel(mux, () => { });
        mux.Register(snd);
        mux.BindServerChannelIds([id]);
        var stamps = new List<long>();
        snd.AudioReceived += p => stamps.Add((long)p.Timestamp.TotalMilliseconds);
        snd.OnDataReceived(BuildSndcFormats(6, (1, 2, 48000, 4, 16)));
        foreach (ushort ts in new ushort[] { 65530, 65535, 0, 5, 5, 4, 10 })
        {
            snd.OnDataReceived([2,0,12,0, (byte)ts,(byte)(ts >> 8),0,0,9,0,0,0,1,2,3,4]);
            snd.OnDataReceived([0,0,0,0]);
            snd.DrainPendingEventsOutsideLocks();
            CollectionAssert.AreEqual(new byte[] { 5,0,4,0,(byte)ts,(byte)(ts >> 8),9,0 }, packets[^1]);
        }
        CollectionAssert.AreEqual(new long[] { 65530,65535,65536,65541,65542,65543,65548 }, stamps);
        mux.DisconnectAll();
    }
}

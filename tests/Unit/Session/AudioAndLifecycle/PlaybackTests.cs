using HvRDP.Channels;
using static HvRDP.Tests.AudioAndLifecycle.AudioFixture;

namespace HvRDP.Tests.AudioAndLifecycle;

[TestClass]
public sealed class PlaybackTests
{
    [TestMethod]
    [DataRow("00", "0080")]
    [DataRow("01", "0081")]
    [DataRow("7F", "00FF")]
    [DataRow("80", "0000")]
    [DataRow("81", "0001")]
    [DataRow("FE", "007E")]
    [DataRow("FF", "007F")]
    [DataRow("FF0080", "007F00800000")]
    public void UnsignedMonoExpandsWithoutOffsetOrLostTail(string samples, string expected)
    {
        var p = new Playback(Format(bits: 8));
        p.Send(Wave(Convert.FromHexString(samples)));
        p.Drain();
        var packet = p.Packets.Single();
        Assert.AreEqual(Mono, packet.Format);
        CollectionAssert.AreEqual(Convert.FromHexString(expected), packet.PcmBytes);
        CollectionAssert.AreEqual(Confirm(), p.Replies.Single());
    }

    [TestMethod]
    public void EveryUnsignedCodePreservesStereoInterleaving()
    {
        var p = new Playback(Format(ch: 2, bits: 8));
        p.Send(Wave([.. Enumerable.Range(0, 256).Select(i => (byte)i)]));
        p.Drain();
        var data = p.Packets.Single();
        Assert.AreEqual(4, data.Format.BlockAlign);
        Assert.AreEqual(512, data.PcmBytes.Length);
        for (int i = 0; i < 256; i++)
            Assert.AreEqual((short)(-32768 + i * 256), BitConverter.ToInt16(data.PcmBytes, 2 * i));
    }

    [TestMethod]
    [DataRow(1, 8, 0)]
    [DataRow(2, 8, 1)]
    [DataRow(2, 8, 3)]
    [DataRow(1, 16, 1)]
    [DataRow(1, 16, 3)]
    [DataRow(2, 16, 2)]
    [DataRow(2, 16, 7)]
    [DataRow(1, 32, 2)]
    [DataRow(2, 32, 4)]
    [DataRow(2, 32, 9)]
    public void EmptyOrPartialFramesAreAcknowledgedWithoutConsumingSequence(int channels, int bits, int bytes)
    {
        var p = new Playback(Format(bits == 32 ? 3 : 1, channels, 16000, bits));
        p.Send(Wave(new byte[bytes]));
        CollectionAssert.AreEqual(Confirm(), p.Replies.Single());
        p.Send(Wave(new byte[channels * bits / 8], 8, 3));
        p.Drain();
        Assert.AreEqual(1L, p.Packets.Single().Sequence);
        Assert.AreEqual(channels * (bits == 32 ? 4 : 2), p.Packets[0].PcmBytes.Length);
    }

    [TestMethod]
    [DataRow(0u, 25u, 25L)]
    [DataRow(100u, 100u, 101L)]
    [DataRow(101u, 100u, 102L)]
    [DataRow(uint.MaxValue, 0u, 4294967296L)]
    [DataRow(4294967290u, 17u, 4294967313L)]
    public void MediaTimeIsIndependentOfWrappingTickAndBlock(uint start, uint next, long expected)
    {
        var p = new Playback(Float());
        byte[] samples = Convert.FromHexString("0000803F000080BF");
        p.Send(Wave(samples, 65535, 255, start));
        var wire = Wave(samples, 0, 0, next);
        p.Send(wire);
        Array.Clear(wire);
        p.Drain();
        Assert.HasCount(2, p.Replies);
        CollectionAssert.AreEqual(Confirm(65535, 255), p.Replies[0]);
        CollectionAssert.AreEqual(Confirm(0, 0), p.Replies[1]);
        Assert.AreEqual(TimeSpan.FromMilliseconds(start), p.Packets[0].Timestamp);
        Assert.AreEqual(TimeSpan.FromMilliseconds(expected), p.Packets[1].Timestamp);
        Assert.AreEqual(2L, p.Packets[1].Sequence);
        CollectionAssert.AreEqual(samples, p.Packets[1].PcmBytes);
    }

    [TestMethod]
    [DataRow(2)]
    [DataRow(4)]
    [DataRow(6)]
    [DataRow(8)]
    public void LegacyPrefixIsCopiedOnceAndOnlyDeclaredTailIsPlayed(int length)
    {
        var p = new Playback(Format());
        var first = Info(length, 65534, 255);
        p.Send(first);
        Array.Clear(first);
        Assert.IsEmpty(p.Replies);
        p.Send([0, 0, 0, 0, 5, 6, 7, 8]);
        p.Send(Info(4, 2, 0));
        p.Send([0, 0, 0, 0]);
        p.Drain();
        CollectionAssert.AreEqual(Enumerable.Range(1, length).Select(i => (byte)i).ToArray(), p.Packets[0].PcmBytes);
        CollectionAssert.AreEqual(Confirm(65534, 255), p.Replies[0]);
        CollectionAssert.AreEqual(Confirm(2, 0), p.Replies[1]);
        Assert.AreEqual(TimeSpan.FromMilliseconds(65538), p.Packets[1].Timestamp);
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(3)]
    [DataRow(4)]
    [DataRow(7)]
    public void TruncatedBodyClearsPendingWaveAndAllowsNextHeader(int length)
    {
        var p = new Playback(Format());
        p.Send(Info(8));
        Violation(() => p.Send(new byte[length]));
        p.Send(Wave([9, 10], 12, 6));
        p.Drain();
        CollectionAssert.AreEqual(Confirm(12, 6), p.Replies.Single());
        CollectionAssert.AreEqual(new byte[] { 9, 10 }, p.Packets.Single().PcmBytes);
    }

    [TestMethod]
    [DataRow("0600040034120004")]
    [DataRow("04000400FFFFFFFF")]
    public void InterleavedControlMustNeverBecomeAudibleSamples(string control)
    {
        var p = new Playback(Format());
        p.Send(Info(8));
        // Rejecting the interrupted wave is safe too. No control bytes may reach the endpoint.
        try { p.Send(Convert.FromHexString(control)); }
        catch (HvRdpProtocolException ex) when (ex.ErrorCode == HvRdpErrorCode.ProtocolViolation) { }
        p.Drain();
        Assert.IsEmpty(p.Packets, string.Join(",", p.Packets.Select(x => Convert.ToHexString(x.PcmBytes))));
    }

    [TestMethod]
    public void StaticTrainingAndWaveCannotConsumePendingDynamicBody()
    {
        var p = new Playback(Format());
        p.Create(5);
        p.Data(5, PlaybackOffer(Format()));
        p.Data(5, Info(6));
        byte[] training = Snd(6, [40, 30, 20, 10]);
        p.Send(training);
        p.Send(Wave([11, 22]));
        p.Data(5, [0, 0, 0, 0, 5, 6]);
        p.Drain();
        CollectionAssert.AreEqual(training, p.Replies[0]);
        CollectionAssert.AreEqual(Confirm(), p.Replies[1]);
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3, 4, 5, 6 }, p.Packets.Single().PcmBytes);
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("060004")]
    [DataRow("06000400010203")]
    [DataRow("06000300010203")]
    [DataRow("07000000")]
    [DataRow("0D000B000000000000000000000000")]
    [DataRow("02000700000000000000000000000000")]
    [DataRow("02000C000000000000000000000000")]
    public void MalformedHeaderOrBodyIsNotAcknowledged(string hex)
    {
        var p = new Playback(Format());
        Violation(() => p.Send(Convert.FromHexString(hex)));
        p.Drain();
        Assert.IsEmpty(p.Replies);
        Assert.IsEmpty(p.Packets);
    }

    [TestMethod]
    [DataRow(true, 1)]
    [DataRow(true, 65535)]
    [DataRow(false, 1)]
    [DataRow(false, 65535)]
    public void InvalidIndexDoesNotArmBodyOrAdvanceClock(bool legacy, int index)
    {
        var p = new Playback(Format());
        Violation(() => p.Send(legacy ? Info(4, index: index) : Wave([0, 0], index: index)));
        p.Send(Wave([7, 8], media: 77));
        p.Drain();
        Assert.HasCount(1, p.Replies);
        Assert.AreEqual(TimeSpan.FromMilliseconds(77), p.Packets.Single().Timestamp);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void RepeatedOpensPreferReadyDynamicThenReturnToStatic(bool reuseId)
    {
        var p = new Playback(Format());
        for (byte n = 1; n <= 8; n++)
        {
            byte id = reuseId ? (byte)1 : n;
            p.Create(id);
            p.Send(Wave([n, 1]));
            p.Data(id, PlaybackOffer(Float()));
            p.Send(Wave([n, 2]));
            p.Data(id, Wave([n, 3, 0, 0, 0, 0, 0, 0]));
            p.Data(id, Info(8));
            p.Close(id);
            p.Send(Wave([n, 4]));
            p.Drain();
            Assert.IsTrue(p.Output.IsAvailable);
            Assert.HasCount(n * 3, p.Packets);
            CollectionAssert.AreEqual(new byte[] { 1, 3, 4 }, p.Packets.TakeLast(3).Select(x => x.PcmBytes[1]).ToArray());
            Assert.AreEqual(Stereo, p.Packets[^2].Format);
            Assert.AreEqual(Mono, p.Packets[^1].Format);
        }
        CollectionAssert.AreEqual(new[] { true }, p.Available);
        Assert.HasCount(24, p.Replies);
    }

    [TestMethod]
    public void OnlyCurrentReadyDynamicInstancePublishesWhenPreviousIdStillExists()
    {
        var p = new Playback(Format());
        foreach (byte id in new byte[] { 4, 5 })
        {
            p.Create(id);
            p.Data(id, PlaybackOffer(Format()));
        }
        p.Data(4, Wave([4, 4]));
        p.Close(4);
        p.Data(5, Wave([5, 5]));
        p.Send(Wave([6, 6]));
        p.Drain();
        CollectionAssert.AreEqual(new byte[] { 5 }, p.Packets.Select(x => x.PcmBytes[0]).ToArray());
    }

    [TestMethod]
    public void AvailabilityObserverTracksUnnegotiatedDynamicReplacement()
    {
        var p = new Playback();
        p.Create(4);
        p.Data(4, PlaybackOffer(Format()));
        p.Drain();
        Assert.IsTrue(p.Available.Single());
        p.Create(5);
        p.Drain();
        Assert.AreEqual(p.Output.IsAvailable, p.Available.Last(), "Last delivered availability disagrees with endpoint.");
        p.Data(5, PlaybackOffer(Float()));
        p.Drain();
        Assert.IsTrue(p.Available.Last());
        Assert.IsTrue(p.Output.IsAvailable);
    }

    [TestMethod]
    public void ClosingSoleDynamicBindingRaisesOneEdgeEachWay()
    {
        var p = new Playback();
        p.Create(9);
        p.Data(9, PlaybackOffer(Format()));
        p.Data(9, PlaybackOffer(Format()));
        p.Close(9);
        p.Drain();
        Assert.IsFalse(p.Output.IsAvailable);
        CollectionAssert.AreEqual(new[] { true, false }, p.Available);
    }

    [TestMethod]
    public void DisconnectDropsUndeliveredSamplesAndAbandonsHalfWave()
    {
        var p = new Playback(Format());
        p.Drain();
        p.Send(Wave([9, 9]));
        p.Send(Info(8));
        p.Output.OnDisconnected();
        p.Send(PlaybackOffer(Float()));
        p.Drain();
        Assert.IsEmpty(p.Packets);
        Assert.IsFalse(p.Output.IsAvailable);
        p.Output.OnConnected(1005);
        p.Send(PlaybackOffer(Format()));
        p.Send(Wave([7, 7]));
        p.Drain();
        CollectionAssert.AreEqual(new byte[] { 7, 7 }, p.Packets.Single().PcmBytes);
        CollectionAssert.AreEqual(new[] { true, false, true }, p.Available);
    }

    [TestMethod]
    [DataRow(255, 2, 255)]
    [DataRow(256, 2, 256)]
    [DataRow(257, 2, 256)]
    [DataRow(513, 2, 256)]
    [DataRow(128, 32768, 128)]
    [DataRow(129, 32768, 128)]
    [DataRow(65, 65522, 64)]
    public void QueueKeepsExactNewestSuffixAndAvailability(int count, int bytes, int retained)
    {
        var p = new Playback(Format());
        var data = new byte[bytes];
        for (int i = 1; i <= count; i++)
        {
            Word(i).CopyTo(data, 0);
            p.Send(Wave(data, i, (byte)i, (uint)i));
        }
        Assert.IsEmpty(p.Packets);
        p.Drain();
        p.Drain();
        Assert.HasCount(count, p.Replies);
        CollectionAssert.AreEqual(new[] { true }, p.Available);
        Assert.HasCount(retained, p.Packets);
        for (int i = 0; i < retained; i++)
        {
            int expected = count - retained + i + 1;
            Assert.AreEqual((long)expected, p.Packets[i].Sequence);
            Assert.AreEqual((ushort)expected, BitConverter.ToUInt16(p.Packets[i].PcmBytes));
        }
    }

    [TestMethod]
    public void ExpandedPcmIsChargedAtDeliveredSize()
    {
        var p = new Playback(Format(bits: 8));
        var wave = Wave(new byte[32768]);
        for (int i = 0; i < 65; i++) p.Send(wave);
        p.Drain();
        Assert.HasCount(64, p.Packets);
        Assert.AreEqual(2L, p.Packets[0].Sequence);
        Assert.AreEqual(HvRdpLimits.MaxAudioOutputQueueBytes, p.Packets.Sum(x => x.PcmBytes.Length));
    }
}

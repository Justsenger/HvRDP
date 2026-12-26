using HvRDP.Channels;
using static HvRDP.Tests.AudioAndLifecycle.AudioFixture;

namespace HvRDP.Tests.AudioAndLifecycle;

[TestClass]
public sealed class NegotiationTests
{
    [TestMethod]
    [DataRow(0, 1, 16000, 16, 2, false, false)]
    [DataRow(2, 2, 44100, 16, 4, false, false)]
    [DataRow(65535, 2, 48000, 32, 8, false, false)]
    [DataRow(1, 0, 16000, 16, 0, false, false)]
    [DataRow(3, 3, 48000, 32, 12, false, false)]
    [DataRow(1, 3, 16000, 8, 3, false, false)]
    [DataRow(1, 1, 7999, 16, 2, false, false)]
    [DataRow(1, 1, 8000, 16, 2, true, true)]
    [DataRow(1, 2, 96000, 16, 4, true, true)]
    [DataRow(1, 2, 96001, 16, 4, false, false)]
    [DataRow(3, 1, 7999, 32, 4, false, false)]
    [DataRow(3, 2, 8000, 32, 8, true, true)]
    [DataRow(3, 1, 96000, 32, 4, true, true)]
    [DataRow(3, 2, 96001, 32, 8, false, false)]
    [DataRow(1, 1, 8000, 8, 1, true, false)]
    [DataRow(1, 2, 96000, 8, 2, true, false)]
    [DataRow(1, 1, 44100, 24, 3, false, false)]
    [DataRow(1, 2, 44100, 32, 8, false, false)]
    [DataRow(3, 1, 48000, 16, 2, false, false)]
    [DataRow(3, 2, 44100, 64, 16, false, false)]
    [DataRow(1, 1, 16000, 8, 2, false, false)]
    [DataRow(1, 2, 16000, 16, 3, false, false)]
    [DataRow(1, 1, 16000, 16, 0, false, false)]
    [DataRow(3, 2, 48000, 32, 4, false, false)]
    [DataRow(3, 1, 48000, 32, 8, false, false)]
    public void BothEndpointsFilterWireFormats(int tag, int channels, int rate, int bits, int align,
        bool playable, bool recordable)
    {
        var format = Format(tag, channels, rate, bits, align);
        var playback = new Playback();
        playback.Send(PlaybackOffer(format));
        var reply = playback.Replies[0];
        Assert.AreEqual(playable, playback.Output.IsAvailable);
        Assert.AreEqual(playable ? 1 : 0, (int)BitConverter.ToUInt16(reply, 18));
        CollectionAssert.AreEqual(playable ? format : Array.Empty<byte>(), reply[24..]);

        var capture = new Capture(false);
        capture.Input.OnDataReceived(CaptureOffer(format));
        CollectionAssert.AreEqual(new byte[] { 5 }, capture.Replies[0]);
        CollectionAssert.AreEqual(recordable ? CaptureOffer(format) : CaptureOffer(), capture.Replies[1]);
        capture.Input.OnDataReceived(Open());
        Assert.AreEqual(recordable, capture.Input.IsAvailable);
        if (recordable)
        {
            var sample = tag == 3 ? HvRdpAudioSampleFormat.Float32LittleEndian : HvRdpAudioSampleFormat.Signed16LittleEndian;
            Assert.AreEqual(new HvRdpAudioFormat((uint)rate, (ushort)channels, sample), capture.Input.ActiveFormat);
        }
        else Assert.IsNull(capture.Input.ActiveFormat);
    }

    [TestMethod]
    [DataRow(0, 6, false)]
    [DataRow(5, 5, false)]
    [DataRow(6, 6, true)]
    [DataRow(8, 8, true)]
    [DataRow(9, 8, true)]
    [DataRow(65535, 8, true)]
    public void PlaybackReplyUsesUnalignedVersionAndQualityGate(int offered, int chosen, bool quality)
    {
        var p = new Playback();
        var request = PlaybackOffer(Format());
        request[20] = 255;
        Word(offered).CopyTo(request, 21);
        p.Send(request);
        Assert.HasCount(quality ? 2 : 1, p.Replies);
        CollectionAssert.AreEqual(new byte[] { 0, (byte)chosen, 0, 0 }, p.Replies[0][20..24]);
        if (quality) CollectionAssert.AreEqual(new byte[] { 12, 0, 4, 0, 2, 0, 0, 0 }, p.Replies[1]);
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(1)]
    [DataRow(63)]
    [DataRow(64)]
    [DataRow(65)]
    public void FormatCapCountsAcceptedEntriesAndPreservesOrder(int count)
    {
        byte[][] valid = [.. Enumerable.Range(0, count).Select(i => Format(rate: 8000 + i))];
        byte[][] offered = [Format(tag: 2, extra: 5), .. valid];
        byte[][] expected = [.. valid.Take(64)];
        var p = new Playback();
        p.Send(PlaybackOffer(offered));
        CollectionAssert.AreEqual(PlaybackOffer(expected)[18..], p.Replies[0][18..]);
        var c = new Capture(false);
        c.Input.OnDataReceived(CaptureOffer(offered));
        CollectionAssert.AreEqual(CaptureOffer(expected), c.Replies[1]);
    }

    [TestMethod]
    public void NormalizesZeroByteRateAndSkipsFormatExtensionsWithoutShiftingIndices()
    {
        var entries = new[] { Format(2, extra: 9), Format(average: 0, extra: 3), Float() };
        var p = new Playback();
        p.Send(PlaybackOffer(entries));
        CollectionAssert.AreEqual(PlaybackOffer(Format(), Float())[18..], p.Replies[0][18..]);
        p.Send(Wave(new byte[8], index: 1));
        p.Drain();
        Assert.AreEqual(Stereo, p.Packets.Single().Format);
        var c = new Capture(false);
        c.Input.OnDataReceived(CaptureOffer(entries));
        CollectionAssert.AreEqual(CaptureOffer(Format(), Float()), c.Replies[1]);
        c.Input.OnDataReceived(Open(1));
        Assert.AreEqual(Stereo, c.Input.ActiveFormat);
    }

    [TestMethod]
    [DataRow(false, 1)]
    [DataRow(false, 17)]
    [DataRow(false, 18)]
    [DataRow(false, 21)]
    [DataRow(true, 1)]
    [DataRow(true, 17)]
    [DataRow(true, 18)]
    [DataRow(true, 21)]
    public void IncompleteSecondEntryCannotReplacePriorTable(bool input, int remaining)
    {
        byte[] last = Format(extra: 4)[..remaining];
        if (input)
        {
            var c = new Capture();
            Violation(() => c.Input.OnDataReceived(CaptureOffer(Float(), last)));
            Assert.IsEmpty(c.Replies);
            c.Input.OnDataReceived(Open());
            Assert.AreEqual(Mono, c.Input.ActiveFormat);
        }
        else
        {
            var p = new Playback(Format());
            Violation(() => p.Send(PlaybackOffer(Float(), last)));
            Assert.IsEmpty(p.Replies);
            p.Send(Wave([1, 2]));
            p.Drain();
            Assert.AreEqual(Mono, p.Packets.Single().Format);
        }
    }

    [TestMethod]
    [DataRow(1u, 1u)]
    [DataRow(2u, 2u)]
    [DataRow(3u, 2u)]
    [DataRow(uint.MaxValue, 2u)]
    public void CaptureVersionResponse(uint offered, uint selected)
    {
        var c = new Capture(false);
        c.Input.OnDataReceived([1, .. Dword(offered)]);
        CollectionAssert.AreEqual((byte[])[1, .. Dword(selected)], c.Replies.Single());
        Assert.IsFalse(c.Input.IsAvailable);
    }

    [TestMethod]
    [DataRow("01")]
    [DataRow("01010000")]
    [DataRow("0100000000")]
    [DataRow("0201000000000000")]
    [DataRow("02FFFFFFFF00000000")]
    [DataRow("0301000000000000")]
    [DataRow("07000000")]
    public void BrokenInputControlDoesNotDisturbOpenDevice(string hex)
    {
        var c = new Capture();
        Violation(() => c.Input.OnDataReceived(Convert.FromHexString(hex)));
        Assert.IsEmpty(c.Replies);
        Assert.AreEqual(Mono, c.Input.ActiveFormat);
        Assert.IsTrue(c.Input.SendAudio(Mono, [1, 2]));
    }
}

using HvRDP.Channels;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace HvRDP.UnitTests;

public sealed partial class M4ChannelsAndSecurityTests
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
}

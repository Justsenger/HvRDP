using HvRDP.Channels;
using static HvRDP.Tests.AudioAndLifecycle.AudioFixture;

namespace HvRDP.Tests.AudioAndLifecycle;

[TestClass]
public sealed class CaptureTests
{
    [TestMethod]
    [DataRow(0u, 0u, true)]
    [DataRow(1u, 1u, true)]
    [DataRow(0u, 2147483646u, true)]
    [DataRow(0u, 2147483647u, false)]
    [DataRow(0u, uint.MaxValue, false)]
    [DataRow(2u, 160u, false)]
    [DataRow(uint.MaxValue, 160u, false)]
    public void OpenReplyTracksResultAndInvalidOpenRevokesPreviousDevice(uint index, uint frames, bool valid)
    {
        var c = new Capture();
        c.Input.OnDataReceived(Open(index, frames));
        Assert.AreEqual(valid, c.Input.IsAvailable);
        Assert.HasCount(valid ? 2 : 1, c.Replies);
        if (valid)
        {
            CollectionAssert.AreEqual(Change(index), c.Replies[0]);
            CollectionAssert.AreEqual(new byte[] { 4, 0, 0, 0, 0 }, c.Replies[1]);
            Assert.AreEqual(index == 0 ? Mono : Stereo, c.Input.ActiveFormat);
            Assert.AreEqual(frames, c.Input.FramesPerPacket);
        }
        else
        {
            CollectionAssert.AreEqual(new byte[] { 4, 0x57, 0, 7, 0x80 }, c.Replies[0]);
            Assert.IsNull(c.Input.ActiveFormat);
            Assert.IsFalse(c.Input.SendAudio(Mono, [1, 2]));
        }
    }

    [TestMethod]
    [DataRow(0u, 0, false)]
    [DataRow(0u, 1, false)]
    [DataRow(0u, 2, true)]
    [DataRow(0u, 3, false)]
    [DataRow(0u, 1048576, true)]
    [DataRow(0u, 1048578, false)]
    [DataRow(1u, 4, false)]
    [DataRow(1u, 7, false)]
    [DataRow(1u, 8, true)]
    [DataRow(1u, 9, false)]
    [DataRow(1u, 1048576, true)]
    [DataRow(1u, 1048584, false)]
    public void SendChecksWholeFramesBeforeEmittingIncoming(uint index, int length, bool accepted)
    {
        var c = new Capture(index: index);
        var data = new byte[length];
        if (length > 0) data[^1] = 0xA5;
        Assert.AreEqual(accepted, c.Input.SendAudio(index == 0 ? Mono : Stereo, data));
        Assert.HasCount(accepted ? 2 : 0, c.Replies);
        if (!accepted) return;
        CollectionAssert.AreEqual(new byte[] { 5 }, c.Replies[0]);
        Assert.AreEqual((byte)6, c.Replies[1][0]);
        Assert.IsTrue(c.Replies[1].AsSpan(1).SequenceEqual(data));
    }

    [TestMethod]
    [DataRow(8000, 1, 0)]
    [DataRow(16000, 2, 0)]
    [DataRow(16000, 1, 1)]
    [DataRow(16000, 1, 2)]
    [DataRow(16000, 0, 0)]
    [DataRow(96001, 1, 0)]
    public void MismatchIsRejectedEvenWhenByteLengthFits(int rate, int channels, int encoding)
    {
        var c = new Capture();
        Assert.IsFalse(c.Input.SendAudio(new((uint)rate, (ushort)channels, (HvRdpAudioSampleFormat)encoding), new byte[8]));
        Assert.IsEmpty(c.Replies);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void ActiveFormatTransitionIsPublishedWhileDeviceRemainsAvailable(bool reopen)
    {
        var c = new Capture();
        c.Input.DrainPendingEventsOutsideLocks();
        var observed = new List<HvRdpAudioFormat?>();
        c.Input.AvailabilityChanged += _ => observed.Add(c.Input.ActiveFormat);
        c.Input.OnDataReceived(reopen ? Open(1) : Change(1));
        c.Input.DrainPendingEventsOutsideLocks();
        Assert.AreEqual(Stereo, c.Input.ActiveFormat);
        Assert.IsFalse(c.Input.SendAudio(Mono, new byte[8]));
        Assert.IsTrue(c.Input.SendAudio(Stereo, new byte[8]));
        CollectionAssert.AreEqual(new HvRdpAudioFormat?[] { Stereo }, observed,
            "IHvRdpAudioInputEndpoint.AvailabilityChanged must notify a negotiated format change.");
    }

    [TestMethod]
    public void OutOfRangeFormatChangeIsSilentAndPreservesPriorFormat()
    {
        var c = new Capture();
        c.Input.OnDataReceived(Change(2));
        c.Input.DrainPendingEventsOutsideLocks();
        Assert.AreEqual(Mono, c.Input.ActiveFormat);
        CollectionAssert.AreEqual(new[] { true }, c.Available);
        Assert.IsEmpty(c.Replies);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ClosingInsideFirstControlReplySuppressesRemainingWrites(bool opening)
    {
        await Worker(() =>
        {
            var c = new Capture(false);
            if (opening) c.Input.OnDataReceived(CaptureOffer(Format()));
            c.Replies.Clear();
            c.Hook = _ => c.Input.OnClose();
            c.Input.OnDataReceived(opening ? Open() : CaptureOffer(Format()));
            Assert.IsFalse(c.Input.IsAvailable);
            Assert.HasCount(1, c.Replies, "Second control PDU was sent after OnClose returned.");
        }).WaitAsync(TimeSpan.FromSeconds(8));
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(1)]
    [DataRow(2)]
    public async Task ReentrantTransitionDiscardsBothDequeuedAndQueuedOldSamples(int transition)
    {
        await Worker(() =>
        {
            var c = new Capture();
            var replacement = new List<byte[]>();
            c.Hook = _ =>
            {
                c.Hook = null;
                Assert.IsTrue(c.Input.SendAudio(Mono, [3, 4]));
                if (transition == 0) c.Input.OnClose();
                if (transition == 1) c.Input.OnDataReceived(Change(1));
                if (transition == 2) Bind(c.Input, p => replacement.Add(p.ToArray()), id: 42);
            };
            Assert.IsTrue(c.Input.SendAudio(Mono, [1, 2]));
            Assert.IsFalse(c.Replies.Concat(replacement).Any(p => p[0] == 6));
            if (transition == 0) Assert.IsFalse(c.Input.SendAudio(Mono, [5, 6]));
            else
            {
                Assert.IsTrue(c.Input.SendAudio(transition == 1 ? Stereo : Mono, new byte[8]));
                Assert.AreEqual((byte)6, (transition == 1 ? c.Replies : replacement)[^1][0]);
            }
        }).WaitAsync(TimeSpan.FromSeconds(8));
    }

    [TestMethod]
    [DataRow(64, 2, 0)]
    [DataRow(64, 2, 1)]
    [DataRow(64, 2, 5)]
    [DataRow(4, 262144, 0)]
    [DataRow(4, 262144, 1)]
    public async Task QueueKeepsLatestCaptureAtCountOrByteLimit(int capacity, int bytes, int extra)
    {
        await Worker(() =>
        {
            var c = new Capture();
            var data = new byte[bytes];
            int accepted = 0;
            // A nested sender can fill the queue deterministically while the outer writer owns the drain.
            c.Hook = _ =>
            {
                c.Hook = null;
                for (int i = 1; i <= capacity + extra; i++)
                {
                    data[0] = (byte)i;
                    if (c.Input.SendAudio(Mono, data)) accepted++;
                }
                Array.Clear(data);
            };
            Assert.IsTrue(c.Input.SendAudio(Mono, [0, 0]));
            Assert.HasCount(2 * (capacity + 1), c.Replies);
            var ids = c.Replies.Where(p => p[0] == 6).Select(p => (int)p[1]).ToArray();
            int[] expected = [0, .. Enumerable.Range(1 + extra, capacity)];
            CollectionAssert.AreEqual(expected, ids, $"Accepted {accepted} of {capacity + extra} queued buffers.");
            Assert.AreEqual(capacity + extra, accepted);
            Assert.IsTrue(c.Input.SendAudio(Mono, new byte[HvRdpLimits.MaxAudioInputQueueBytes]));
        }).WaitAsync(TimeSpan.FromSeconds(8));
    }

    [TestMethod]
    [DataRow(5)]
    [DataRow(6)]
    public async Task WireExceptionReleasesDrainAndAllowsNewGeneration(int failAt)
    {
        await Worker(() =>
        {
            var c = new Capture();
            c.Hook = p =>
            {
                if (p[0] == failAt) throw new IOException("test write");
            };
            Assert.ThrowsExactly<IOException>(() => c.Input.SendAudio(Mono, [1, 2]));
            c.Input.OnClose();
            var next = new List<byte[]>();
            Bind(c.Input, p => next.Add(p.ToArray()), 1, 5);
            Assert.IsTrue(c.Input.SendAudio(Stereo, new byte[8]));
            CollectionAssert.AreEqual(new byte[] { 5, 2, 7, 4, 5, 6 }, next.Select(p => p[0]).ToArray());
        }).WaitAsync(TimeSpan.FromSeconds(8));
    }

    [TestMethod]
    [DataRow(5)]
    [DataRow(6)]
    public async Task CloseCannotPassInFlightCallback(int blockAt)
    {
        var c = new Capture();
        using var inside = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        using var closing = new ManualResetEventSlim();
        int closed = 0;
        c.Hook = p =>
        {
            if (p[0] == blockAt)
            {
                inside.Set();
                Assert.IsTrue(resume.Wait(TimeSpan.FromSeconds(8)));
            }
            Assert.AreEqual(0, Volatile.Read(ref closed));
        };
        var sender = Worker(() => Assert.IsTrue(c.Input.SendAudio(Mono, [1, 2])));
        Assert.IsTrue(inside.Wait(TimeSpan.FromSeconds(8)));
        var closer = Worker(() =>
        {
            closing.Set();
            c.Input.OnClose();
            Volatile.Write(ref closed, 1);
        });
        try
        {
            Assert.IsTrue(closing.Wait(TimeSpan.FromSeconds(8)));
            Assert.IsFalse(SpinWait.SpinUntil(() => closer.IsCompleted, 50));
        }
        finally
        {
            resume.Set();
            await Task.WhenAll(sender, closer).WaitAsync(TimeSpan.FromSeconds(8));
        }
        Assert.IsFalse(c.Input.SendAudio(Mono, [3, 4]));
        CollectionAssert.AreEqual(new byte[] { 5, 6 }, c.Replies.Select(p => p[0]).ToArray());
    }
}

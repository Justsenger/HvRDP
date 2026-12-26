using HvRDP.Memory;
using HvRDP.Protocol;

namespace HvRDP.Tests.DisplayAndInput;

[TestClass]
public sealed class KeyboardTests
{
    [TestMethod]
    [DataRow(0x36, true, false)]
    [DataRow(0x45, true, false)]
    [DataRow(0x36, false, false)]
    [DataRow(0x45, false, false)]
    [DataRow(0x35, true, true)]
    [DataRow(0x37, true, true)]
    [DataRow(0x44, true, true)]
    [DataRow(0x46, true, true)]
    [DataRow(0x1d, true, true)]
    [DataRow(0x1d, false, false)]
    [DataRow(0x01, false, false)]
    [DataRow(0xff, true, true)]
    public Task SingleAndBatchPreserveMakeBreakAndNormalizeExactly(int value, bool requested, bool normalized)
        => Offline.CheckInput(runtime =>
        {
            ushort code = (ushort)value;
            var input = runtime.Input;
            Assert.IsTrue(input.SendScanCode(code, requested, true));
            Assert.IsTrue(input.SendScanCodes([new(code, requested, false), new(code, requested, true)]));
            Assert.IsTrue(input.SendScanCode(code, requested, false));
            var q = runtime.Run.Outbound;
            Assert.AreEqual(4, q.Count);
            foreach (bool down in (ReadOnlySpan<bool>)[true, false, true, false])
            {
                var key = Offline.Read(q);
                Assert.AreEqual(OutboundCommandKind.ScanCode, key.Kind);
                Assert.AreEqual((code, normalized, down), (key.Code, key.Extended, key.Down));
                // The serializer is also a normalization boundary for directly constructed commands.
                key.Extended = requested;
                byte[] encoded = FastPathCodec.EncodeInputCommand(key);
                byte flags = (byte)((normalized ? 2 : 0) | (down ? 0 : 1));
                CollectionAssert.AreEqual(new byte[] { 4, 4, flags, (byte)code }, encoded);
            }
        });

    [TestMethod]
    [DataRow(0, 0)]
    [DataRow(256, 63)]
    [DataRow(65535, 127)]
    public void InvalidScanCodeRollsBackEntireBatch(int value, int index)
    {
        using var q = new OutboundQueue();
        var batch = Enumerable.Repeat(new HvRdpKeyEvent(30, false, true), 128).ToArray();
        batch[index] = new((ushort)value, false, false);
        Assert.IsTrue(q.TryEnqueueScanCode(0x1d, true, true));
        Assert.IsFalse(q.TryEnqueueScanCode((ushort)value, true, true));
        Assert.IsFalse(q.TryEnqueueScanCodes(batch));
        Assert.AreEqual(1, q.Count);
        Assert.AreEqual((ushort)0x1d, Offline.Read(q).Code);
        Assert.IsFalse(q.TryDequeue(out _));
    }

    [TestMethod]
    [DataRow(0, 0, false)]
    [DataRow(0, 129, false)]
    [DataRow(128, 128, true)]
    [DataRow(129, 128, false)]
    [DataRow(254, 2, true)]
    [DataRow(255, 2, false)]
    public void BatchInsertionIsAllOrNothingAtBothLimits(int used, int size, bool accepted)
    {
        using var q = new OutboundQueue();
        for (int i = 0; i < used; ++i) Assert.IsTrue(q.TryEnqueueScanCode(30, false, false));
        var batch = Enumerable.Range(0, size).Select(i => new HvRdpKeyEvent(0x45, true, i % 2 == 0)).ToArray();
        Assert.AreEqual(accepted, q.TryEnqueueScanCodes(batch));
        Assert.AreEqual(used + (accepted ? size : 0), q.Count);
        for (int i = 0; i < used; ++i) Assert.AreEqual((ushort)30, Offline.Read(q).Code);
        if (accepted)
        {
            foreach (var e in batch)
            {
                var key = Offline.Read(q);
                Assert.AreEqual((e.ScanCode, e.Down, false), (key.Code, key.Down, key.Extended));
            }
        }
        Assert.AreEqual(0, q.Count);
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(254)]
    [DataRow(255)]
    [DataRow(256)]
    public Task PauseUsesOneSlotAndBothSequencesInOnePacket(int used)
        => Offline.CheckInput(runtime =>
        {
            var q = runtime.Run.Outbound;
            for (int i = 0; i < used; ++i) Assert.IsTrue(runtime.Input.SendScanCode(30, false, i % 2 == 0));
            Assert.AreEqual(used < 256, runtime.Input.SendPause());
            if (used == 256)
            {
                Assert.IsTrue(Offline.Read(q).Down);
                Assert.IsTrue(runtime.Input.SendPause());
            }
            for (int i = used == 256 ? 1 : 0; i < used; ++i)
            {
                var key = Offline.Read(q);
                Assert.AreEqual((OutboundCommandKind.ScanCode, i % 2 == 0), (key.Kind, key.Down));
            }
            var pause = Offline.Read(q);
            Assert.AreEqual(OutboundCommandKind.PauseKey, pause.Kind);
            Assert.AreEqual(0, q.Count);
            CollectionAssert.AreEqual(new byte[] { 16, 10, 4, 0x1d, 0, 0x45, 5, 0x1d, 1, 0x45 },
                FastPathCodec.EncodeInputCommand(pause));
        });

    [TestMethod]
    [DataRow(0, true)]
    [DataRow(15, true)]
    [DataRow(16, false)]
    [DataRow(255, false)]
    public Task OnlySyncCanPrecedeFirstPresentedFrame(int toggles, bool valid)
        => Offline.CheckInput(runtime =>
        {
            var input = runtime.Input;
            Assert.IsFalse(input.SendScanCode(0x36, true, true));
            Assert.IsFalse(input.SendScanCodes([new(0x1d, true, false)]));
            Assert.IsFalse(input.SendUnicodeKey(0x4e00, true));
            Assert.IsFalse(input.SendPause());
            Assert.IsFalse(input.SendPointer(0, 0));
            Assert.IsFalse(input.SendRelativePointer(1, -1));
            Assert.AreEqual(valid, input.SynchronizeKeyboard((HvRdpKeyboardToggleState)toggles));
            if (valid)
            {
                var sync = Offline.Read(runtime.Run.Outbound);
                Assert.AreEqual((OutboundCommandKind.KeyboardSync, (uint)toggles), (sync.Kind, sync.Toggles));
            }
            Assert.AreEqual(0, runtime.Run.Outbound.Count);
            runtime.PresentDesktop(0, 0);
            Assert.IsFalse(input.SendPause());
            runtime.PresentDesktop(800, 600);
            Assert.IsTrue(input.SendPause());
        }, ready: false);
}

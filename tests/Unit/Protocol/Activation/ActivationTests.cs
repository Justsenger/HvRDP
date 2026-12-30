using System.Buffers.Binary;
using HvRDP.Memory;
using HvRDP.Protocol;
using static HvRDP.Tests.ProtocolActivation.Packets;

namespace HvRDP.Tests.ProtocolActivation;

[TestClass]
public sealed class ActivationTests
{
    private static DemandActiveInfo Parse(byte[] packet)
    {
        Assert.IsTrue(RdpActivationAndPdu.TryParseSlowPathIoPayload(packet, true, null, out bool lic, out var parsed));
        Assert.IsFalse(lic);
        Assert.AreEqual(SlowPathDataPduKind.DemandActive, parsed.Kind);
        return parsed.DemandActive;
    }

    [TestMethod]
    [DataRow(10, 65535, "source length")]
    [DataRow(12, 65535, "combined length beyond frame")]
    [DataRow(12, 3, "combined length below count and pad")]
    [DataRow(12, 31, "last bitmap byte excluded")]
    [DataRow(18, 2, "one missing capability")]
    [DataRow(18, 65535, "count beyond area")]
    [DataRow(24, 3, "block below header length")]
    [DataRow(24, 29, "block would include session id")]
    [DataRow(24, 65535, "oversized block")]
    public void DemandLengthsAndCountMustFitInsideDeclaredArea(int offset, int value, string field)
    {
        byte[] packet = DemandWith(Share, Bitmap(1280, 720));
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(offset), (ushort)value);
        Assert.IsFalse(RdpActivationAndPdu.TryParseSlowPathIoPayload(packet, false, null, out bool lic, out var parsed),
            $"Accepted inconsistent {field}.");
        Assert.IsFalse(lic);
        Assert.AreEqual(default, parsed);
    }

    [TestMethod]
    [DataRow(8192, 200, true)]
    [DataRow(200, 8192, true)]
    [DataRow(8193, 200, false)]
    [DataRow(200, 8193, false)]
    [DataRow(65535, 1, false)]
    public void DesktopDimensionsRespectLibrarySurfaceBound(int width, int height, bool valid)
    {
        var packet = Demand(width: width, height: height);
        Assert.AreEqual(valid, RdpActivationAndPdu.TryParseSlowPathIoPayload(packet, false, null, out _, out var parsed));
        if (valid)
            Assert.AreEqual((width, height), (parsed.DemandActive.DesktopWidth, parsed.DemandActive.DesktopHeight));
        else
            Assert.AreEqual(default, parsed);
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(false, true)]
    [DataRow(true, false)]
    public async Task MissingBitmapOrInputDoesNotInheritPreviousActivation(bool bitmap, bool input)
    {
        var blocks = new List<byte[]> { Block(1, new byte[20]) };
        if (bitmap) blocks.Add(Bitmap(1600, 900));
        if (input) blocks.Add(Input(0x39));
        var next = DemandWith(Share + 1, blocks.ToArray());
        await using var link = new MemoryConnection([.. Indication(Deactivate()), .. Indication(next), .. Disconnect()]);
        link.Run.Activate(Parse(Demand()));
        Assert.IsFalse(await link.Router.ReceiveAsync(link).WaitAsync(TimeSpan.FromSeconds(5)));
        var confirm = ConfirmCaps(SentBody(Frames(link.Output)[0]));
        int w = bitmap ? 1600 : link.Run.Options.Width;
        int h = bitmap ? 900 : link.Run.Options.Height;
        Assert.AreEqual((w, h), (link.Run.ClassicWidth, link.Run.ClassicHeight));
        Assert.AreEqual(((ushort)w, (ushort)h), (Word(confirm[2], 12), Word(confirm[2], 14)));
        Assert.AreEqual(input ? 0x39 : 0, link.Run.InputFlags);
        Assert.AreEqual(input ? 0x39 : 1, (int)Word(confirm[13], 4));
    }

    [TestMethod]
    [DataRow(0, 0, 1, 0)]
    [DataRow(1, 1, 1, 1)]
    [DataRow(128, 128, 128, 128)]
    [DataRow(129, 65535, 128, 128)]
    public void NegotiatedPointerCacheClampsEachField(int color, int pointer, int expectedColor, int expectedPointer)
    {
        var demand = Parse(DemandWith(Share, Block(8, [1, 0, .. Le16(color), .. Le16(pointer)])));
        Assert.AreEqual(((ushort)color, (ushort)pointer), (demand.ColorPointerCacheSize, demand.NewPointerCacheSize));
        var caps = ConfirmCaps(RdpActivationAndPdu.BuildConfirmActiveMcsPayload(demand, User, Options()));
        Assert.AreEqual((ushort)expectedColor, Word(caps[8], 6));
        Assert.AreEqual((ushort)expectedPointer, Word(caps[8], 8));
    }

    [TestMethod]
    [DataRow(27, 0, false)]
    [DataRow(27, 3, true)]
    [DataRow(26, 4096, true)]
    [DataRow(28, 0, true)]
    [DataRow(29, 0, true)]
    [DataRow(30, 2, true)]
    [DataRow(63, 1, false)]
    [DataRow(64, 1, false)]
    [DataRow(65535, 1, false)]
    public void OptionalCapabilityEmissionDoesNotAliasOutOfRangeMaskBits(int type, int value, bool returned)
    {
        var demand = Parse(DemandWith(Share, Block(type, type == 27 ? Le16(value) : Le32((uint)value))));
        Assert.AreEqual(type < 64 ? 1UL << type : 0UL, demand.ServerCapabilityMask);
        var caps = ConfirmCaps(RdpActivationAndPdu.BuildConfirmActiveMcsPayload(demand, User, Options()));
        Assert.AreEqual(returned, caps.ContainsKey((ushort)type));
        Assert.HasCount(returned ? 17 : 16, caps);
        if (type == 29)
        {
            byte[] codecs = caps[29];
            int pos = 5;
            Assert.AreEqual((byte)3, codecs[4]);
            for (int i = 0; i < codecs[4]; i++)
                pos += 19 + Word(codecs, pos + 17);
            Assert.AreEqual(codecs.Length, pos);
        }
    }

    [TestMethod]
    [DataRow(0x0011, false, false, false)]
    [DataRow(0x0081, false, false, false)]
    [DataRow(0x0009, true, false, false)]
    [DataRow(0x0021, true, false, false)]
    [DataRow(0x0039, true, true, false)]
    [DataRow(0x00A9, true, false, true)]
    [DataRow(0x01BD, true, true, true)]
    public async Task ReactivationRechecksQueuedAndNewInputAgainstSecondDemand(
        int flags, bool fast, bool unicode, bool relative)
    {
        const uint next = 0xFEED0001;
        byte[] second = Demand(next, flags, 1920, 1080);
        byte[] bytes = [.. Indication(Demand()), .. Indication(Deactivate()), .. Indication(second), .. Disconnect()];
        await using var link = new MemoryConnection(bytes);
        var runtime = link.Session.Runtime;
        var first = await link.Router.WaitForDemandActiveAsync(link, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(5));
        link.Run.Activate(first);
        runtime.OnConnectedInternal(new(true, true, true, 2));
        runtime.PresentDesktop(first.DesktopWidth, first.DesktopHeight);
        var input = link.Session.Input;
        Assert.IsTrue(input.SendUnicodeKey('A', true));
        Assert.IsTrue(input.SupportsRelativePointer);

        Assert.IsFalse(await link.Router.ReceiveAsync(link).WaitAsync(TimeSpan.FromSeconds(5)));
        CollectionAssert.AreEqual(new[] { (Share, 0), (next, 0) }, link.Resets);
        Assert.AreEqual((next, 1920, 1080), (link.Run.ShareId, link.Run.ClassicWidth, link.Run.ClassicHeight));
        Assert.AreEqual(fast ? flags : 0, link.Run.InputFlags);
        Assert.IsTrue(link.Run.Outbound.TryDequeue(out var queued));
        Assert.AreEqual(OutboundCommandKind.UnicodeKey, queued.Input.Kind);
        Assert.AreEqual(unicode, runtime.AllowsFastInput(queued.Input));
        Assert.AreEqual(unicode, input.SupportsUnicodeInput);
        Assert.AreEqual(unicode, input.SendUnicodeKey('B', true));
        Assert.AreEqual(relative, input.SupportsRelativePointer);
        Assert.AreEqual(relative, runtime.AllowsFastInput(new() { Kind = OutboundCommandKind.RelativePointer }));
        Assert.AreEqual(fast, input.SynchronizeKeyboard(HvRdpKeyboardToggleState.None));

        var frames = Frames(link.Output);
        Assert.HasCount(5, frames);
        var bodies = frames.Select(frame => SentBody(frame)).ToArray();
        foreach (byte[] body in bodies) Assert.AreEqual(next, Dword(body, 6));
        var confirm = ConfirmCaps(bodies[0]);
        Assert.AreEqual((ushort)1920, Word(confirm[2], 12));
        Assert.AreEqual((ushort)1080, Word(confirm[2], 14));
        CollectionAssert.AreEqual(new byte[] { 0x1F, 0x14, 0x14, 0x27 },
            bodies.Skip(1).Select(b => b[14]).ToArray());
        Assert.AreEqual((ushort)4, Word(bodies[2], 18));
        Assert.AreEqual((ushort)1, Word(bodies[3], 18));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task DeactivateUntilDisconnectKeepsInputClosed(bool repeat)
    {
        byte[] body = repeat ? [.. Deactivate(), .. Deactivate()] : Deactivate();
        await using var link = new MemoryConnection([.. Indication(body), .. Disconnect()]);
        link.Run.Activate(Parse(Demand()));
        Assert.IsFalse(await link.Router.ReceiveAsync(link).WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.AreEqual(0, link.Run.InputFlags);
        Assert.HasCount(repeat ? 2 : 1, link.Resets);
        Assert.AreEqual(0L, link.Output.Length);
    }

    private sealed class PausedWrite(int ordinal) : MemoryStream
    {
        private int _writes;
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (++_writes == ordinal)
            {
                Entered.TrySetResult();
                await Release.Task.WaitAsync(TimeSpan.FromSeconds(5));
            }
            cancellationToken.ThrowIfCancellationRequested();
            Write(buffer.Span);
        }
    }

    [TestMethod]
    [DataRow(1)]
    [DataRow(3)]
    [DataRow(5)]
    public async Task GateStaysClosedUntilFinalizationWritesComplete(int ordinal)
    {
        var pause = new PausedWrite(ordinal);
        await using var link = new MemoryConnection(
            [.. Indication([.. Deactivate(), .. Demand(Share + 1, 0x39)]), .. Disconnect()], output: pause);
        link.Run.Activate(Parse(Demand()));
        link.Session.Runtime.OnConnectedInternal(new(true, true, true, 2));
        Task<bool> receive = link.Router.ReceiveAsync(link);
        try
        {
            await pause.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.IsFalse(receive.IsCompleted);
            Assert.AreEqual(Share + 1, Volatile.Read(ref link.Run.ShareId));
            Assert.AreEqual(0, Volatile.Read(ref link.Run.InputFlags));
            Assert.IsFalse(link.Session.Input.SynchronizeKeyboard(HvRdpKeyboardToggleState.None));
            Assert.IsFalse(link.Session.Input.SupportsUnicodeInput);
        }
        finally
        {
            pause.Release.TrySetResult();
            await receive.WaitAsync(TimeSpan.FromSeconds(5));
        }
        Assert.IsTrue(link.Session.Input.SupportsUnicodeInput);
        Assert.IsTrue(link.Session.Input.SynchronizeKeyboard(HvRdpKeyboardToggleState.None));
    }

    [TestMethod]
    public async Task FinalizationBatchBlocksConcurrentWritesAndDropsStaleIoAck()
    {
        var pause = new PausedWrite(3);
        await using var link = new MemoryConnection(
            [.. Indication([.. Deactivate(), .. Demand(Share + 1, 0x39)]), .. Disconnect()], output: pause);
        link.Run.Activate(Parse(Demand()));
        link.Run.Acknowledge(42);
        Assert.IsTrue(link.Run.Outbound.TryDequeue(out var staleAck));
        Task<bool> receive = link.Router.ReceiveAsync(link);
        try
        {
            await pause.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            // Stale ack queued before DeactivateAll must be dropped while deactivated.
            await link.Run.WriteChannelAsync(staleAck, CancellationToken.None);
            // Concurrent MCS send must block until all 5 activation finalization PDUs finish.
            Task concurrent = link.Run.Writer.WriteMcsSendDataAsync(
                link.Run.UserId, link.Run.IoId, 0, new byte[] { 1, 2, 3, 4 }, link.Run.Security, CancellationToken.None).AsTask();
            await Task.Delay(30);
            Assert.IsFalse(concurrent.IsCompleted);
            pause.Release.TrySetResult();
            await receive.WaitAsync(TimeSpan.FromSeconds(5));
            await concurrent.WaitAsync(TimeSpan.FromSeconds(5));
            // Stale ack with old ShareId must also be dropped after reactivation completes.
            await link.Run.WriteChannelAsync(staleAck, CancellationToken.None);
        }
        finally { pause.Release.TrySetResult(); }
        var frames = Frames(pause);
        Assert.HasCount(6, frames);
        var bodies = frames.Take(5).Select(frame => SentBody(frame)).ToArray();
        CollectionAssert.AreEqual(new byte[] { 0x1F, 0x14, 0x14, 0x27 }, bodies.Skip(1).Select(b => b[14]).ToArray());
    }
}

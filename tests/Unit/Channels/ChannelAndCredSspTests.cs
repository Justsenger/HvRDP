using System.Buffers.Binary;
using System.Text;
using HvRDP.Channels;

namespace HvRDP.Tests;

/// <summary>
/// Tests display resize coalescing, clipboard ownership and file transfers, audio
/// conversion and close ordering, and standard RDP security across key rotation.
/// </summary>
[TestClass]
public sealed partial class ChannelAndCredSspTests
{
    [TestMethod]
    public void DispChannel_EnforcesEvenWidth200MsDebounceAndServerAreaLimit()
    {
        var sent = new List<byte[]>();
        var rejections = new List<uint>();
        var disp = new DispChannel(() => { }, err => rejections.Add(err));

        // RequestResize before DVC opens (e.g. virtual machine still at LogonUI) rejects with ERROR_NOT_READY (0x15)
        disp.RequestResize(1280, 720, 100, nowTickMs: 500);
        disp.DrainPendingEventsOutsideLocks();
        Assert.AreEqual(1, rejections.Count);
        Assert.AreEqual(0x15u, rejections[0]);
        rejections.Clear();

        IDynamicChannelInstance inst = disp.AcceptChannel(10, pdu => sent.Add(pdu.ToArray()))!;
        inst.OnOpen();

        // RequestResize after DVC opens but before CAPS_PDU is coalesced until CAPS_PDU arrives
        disp.RequestResize(1365, 768, 150, nowTickMs: 1000);
        Assert.AreEqual(0, sent.Count);

        // Deliver CAPS_PDU: MaxNumMonitors=1, MaxAreaFactorA=4096, MaxAreaFactorB=2160
        byte[] caps = new byte[20];
        BinaryPrimitives.WriteUInt32LittleEndian(caps.AsSpan(0, 4), DispChannel.PduTypeCaps);
        BinaryPrimitives.WriteUInt32LittleEndian(caps.AsSpan(4, 4), 20u);
        BinaryPrimitives.WriteUInt32LittleEndian(caps.AsSpan(8, 4), 1u);
        BinaryPrimitives.WriteUInt32LittleEndian(caps.AsSpan(12, 4), 4096u);
        BinaryPrimitives.WriteUInt32LittleEndian(caps.AsSpan(16, 4), 2160u);
        inst.OnDataReceived(caps);

        Assert.AreEqual(1, sent.Count);
        Assert.AreEqual(56, sent[0].Length);
        Assert.AreEqual(DispChannel.PduTypeMonitorLayout, BinaryPrimitives.ReadUInt32LittleEndian(sent[0].AsSpan(0, 4)));
        // 1365 odd width must be even-aligned to 1364!
        Assert.AreEqual(1364u, BinaryPrimitives.ReadUInt32LittleEndian(sent[0].AsSpan(28, 4)));
        Assert.AreEqual(768u, BinaryPrimitives.ReadUInt32LittleEndian(sent[0].AsSpan(32, 4)));
        Assert.AreEqual(150u, BinaryPrimitives.ReadUInt32LittleEndian(sent[0].AsSpan(48, 4)));
        Assert.AreEqual(100u, BinaryPrimitives.ReadUInt32LittleEndian(sent[0].AsSpan(52, 4))); // DeviceScaleFactor=100

        // Rapid burst within 200ms throttle window coalesces to latest dimensions
        ulong baseTick = (ulong)Environment.TickCount64;
        disp.RequestResize(1600, 900, 125, baseTick + 50);
        disp.RequestResize(1921, 1080, 200, baseTick + 100);
        int countAfterBurst = sent.Count;
        int remainingWait = disp.GetWaitTimeoutMs(baseTick + 120);
        Assert.IsGreaterThan(0, remainingWait);

        // Advance past 200ms throttle interval -> single coalesced PDU with 1920x1080 @ 200%
        Assert.AreEqual(Timeout.Infinite, disp.GetWaitTimeoutMs(baseTick + 350));
        Assert.AreEqual(countAfterBurst + 1, sent.Count);
        byte[] last = sent[^1];
        Assert.AreEqual(1920u, BinaryPrimitives.ReadUInt32LittleEndian(last.AsSpan(28, 4)));
        Assert.AreEqual(1080u, BinaryPrimitives.ReadUInt32LittleEndian(last.AsSpan(32, 4)));
        Assert.AreEqual(200u, BinaryPrimitives.ReadUInt32LittleEndian(last.AsSpan(48, 4)));
        Assert.AreEqual(100u, BinaryPrimitives.ReadUInt32LittleEndian(last.AsSpan(52, 4)));

        // Exceed server MaxArea (4096 * 2160 = 8,847,360 < 4096 * 3000) -> rejected outside lock
        disp.RequestResize(4096, 3000, 100, baseTick + 600);
        disp.DrainPendingEventsOutsideLocks();
        Assert.AreEqual(1, rejections.Count);
    }

    private static StaticChannelMux CreateCapturingStaticMux(string channelName, List<byte[]> capturedCompletePdus, out ushort assignedId)
    {
        _ = channelName;
        assignedId = 1004;
        byte[]? reassembly = null;
        int offset = 0;

        return new StaticChannelMux((_, rawChunk) =>
        {
            uint totalLen = BinaryPrimitives.ReadUInt32LittleEndian(rawChunk.AsSpan(0, 4));
            uint flags = BinaryPrimitives.ReadUInt32LittleEndian(rawChunk.AsSpan(4, 4));
            ReadOnlySpan<byte> body = rawChunk.AsSpan(8);

            if ((flags & StaticChannelMux.ChannelFlagFirst) != 0)
            {
                reassembly = new byte[totalLen];
                offset = 0;
            }

            body.CopyTo(reassembly.AsSpan(offset));
            offset += body.Length;

            if ((flags & StaticChannelMux.ChannelFlagLast) != 0 && reassembly is not null)
            {
                capturedCompletePdus.Add(reassembly);
                reassembly = null;
            }
        });
    }

    private static byte[] BuildServerClipCaps(uint generalFlags)
    {
        byte[] body = new byte[16];
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(0, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(4, 2), CliprdrChannel.CbCapsTypeGeneral);
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(6, 2), 12);
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(8, 4), CliprdrChannel.CbCapsVersion2);
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(12, 4), generalFlags);
        return CliprdrChannel.BuildPacket(CliprdrChannel.CbClipCaps, 0, body);
    }

    private static byte[] BuildFormatDataRequest(uint formatId)
    {
        Span<byte> body = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(body, formatId);
        return CliprdrChannel.BuildPacket(CliprdrChannel.CbFormatDataRequest, 0, body);
    }

    private static byte[] BuildLongFormatList(params (uint Id, string? Name)[] entries)
    {
        using var ms = new MemoryStream();
        Span<byte> tmp = stackalloc byte[4];
        foreach (var (id, name) in entries)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(tmp, id);
            ms.Write(tmp);
            if (!string.IsNullOrEmpty(name))
                ms.Write(Encoding.Unicode.GetBytes(name));
            ms.Write([0, 0]);
        }
        return CliprdrChannel.BuildPacket(CliprdrChannel.CbFormatList, 0, ms.ToArray());
    }

    private static byte[] BuildUtf16DataResponse(string text)
    {
        byte[] bytes = Encoding.Unicode.GetBytes(text + "\0");
        return CliprdrChannel.BuildPacket(CliprdrChannel.CbFormatDataResponse, CliprdrChannel.CbResponseOk, bytes);
    }

    private static byte[] BuildFileContentsRequest(uint streamId, uint listIndex, uint flags, long offset, uint cbRequested)
    {
        Span<byte> body = stackalloc byte[24];
        BinaryPrimitives.WriteUInt32LittleEndian(body[0..4], streamId);
        BinaryPrimitives.WriteUInt32LittleEndian(body[4..8], listIndex);
        BinaryPrimitives.WriteUInt32LittleEndian(body[8..12], flags);
        BinaryPrimitives.WriteUInt32LittleEndian(body[12..16], (uint)((ulong)offset & 0xFFFFFFFFUL));
        BinaryPrimitives.WriteUInt32LittleEndian(body[16..20], (uint)((ulong)offset >> 32));
        BinaryPrimitives.WriteUInt32LittleEndian(body[20..24], cbRequested);
        return CliprdrChannel.BuildPacket(CliprdrChannel.CbFileContentsRequest, 0, body);
    }

    private static async Task WaitUntilCountAsync(List<byte[]> list, int expected)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (list.Count < expected && sw.ElapsedMilliseconds < 2000)
            await Task.Delay(5);
        Assert.IsGreaterThanOrEqualTo(expected, list.Count);
    }
}

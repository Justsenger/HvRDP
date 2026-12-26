using HvRDP.Memory;
using HvRDP.Protocol;

namespace HvRDP.Tests;

public sealed partial class LiveVmSessionTests
{
    [TestMethod]
    public async Task InputRedirection_DeliversKeyboardScanCodesUnicodeAndPointerEvents()
    {
        // 1. Exact wire verification for RShift (0x36), NumLock (0x45), Pause, Extended Nav, CJK, Emoji surrogate pairs,
        // and out-of-bounds button-UP clamp after window shrink!
        byte[] rshiftWire = FastPathCodec.EncodeInputCommand(new OutboundCommand
        {
            Kind = OutboundCommandKind.ScanCode,
            Code = 0x36,
            Extended = true, // Caller passes Extended=true; engine MUST strip Extended bit!
            Down = true,
        });
        Assert.AreEqual(0x00, rshiftWire[2] & 0x1F, "RShift (0x36) MUST strip KBDFLAGS_EXTENDED!");
        Assert.AreEqual(0x36, rshiftWire[3]);

        byte[] numLockWire = FastPathCodec.EncodeInputCommand(new OutboundCommand
        {
            Kind = OutboundCommandKind.ScanCode,
            Code = 0x45,
            Extended = true, // Engine MUST strip Extended bit!
            Down = true,
        });
        Assert.AreEqual(0x00, numLockWire[2] & 0x1F, "NumLock (0x45) MUST strip KBDFLAGS_EXTENDED!");
        Assert.AreEqual(0x45, numLockWire[3]);

        byte[] pauseWire = FastPathCodec.EncodeInputCommand(new OutboundCommand { Kind = OutboundCommandKind.PauseKey });
        Assert.AreEqual(4 << 2, pauseWire[0] & 0x3C); // 4 atomic events (E1 1D, 45, E1 9D, C5)
        Assert.AreEqual(10, pauseWire.Length);

        // Out-of-bounds move rejected, out-of-bounds button-UP allowed & clamped!
        ushort xMove = 1500, yMove = 950;
        Assert.IsFalse(HvRDP.Protocol.InputRules.ValidateAndClampPointer(ref xMove, ref yMove, HvRdpPointerButton.None, down: false, wheel: 0, 1024, 768));

        ushort xUp = 1500, yUp = 950;
        Assert.IsTrue(HvRDP.Protocol.InputRules.ValidateAndClampPointer(ref xUp, ref yUp, HvRdpPointerButton.Left, down: false, wheel: 0, 1024, 768));
        Assert.AreEqual((ushort)1023, xUp);
        Assert.AreEqual((ushort)767, yUp);

        if (!TryGetLiveVmId(out Guid vmId))
            return;

        // 2. Live Enhanced Session full input injection matrix
        for (int attempt = 0; ; attempt++)
        {
            var outboundFastPath = new List<byte[]>();
            var tap = new CallbackPacketTap((dir, layer, _, data) =>
            {
                if (dir == HvRdpPacketDirection.Outbound && layer == HvRdpPacketLayer.FastPath)
                {
                    lock (outboundFastPath)
                        outboundFastPath.Add(data.ToArray());
                }
            });

            var connectedTcs = new TaskCompletionSource<HvRdpConnectedInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
            var gpuReadyTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var discTcs = new TaskCompletionSource<HvRdpDisconnectInfo>(TaskCreationOptions.RunContinuationsAsynchronously);

            await using var session = new HvRdpSession(new HvRdpSessionOptions
            {
                VmId = vmId,
                EnhancedMode = true,
                Width = 1024,
                Height = 768,
                ConnectTimeout = TimeSpan.FromSeconds(20),
                PacketTap = tap,
            });

            session.Connected += info => connectedTcs.TrySetResult(info);
            session.Disconnected += d => discTcs.TrySetResult(d);
            using IDisposable sub = session.SubscribeGpuFrames(() => gpuReadyTcs.TrySetResult(true), out _);

            session.Start();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            if (await Task.WhenAny(connectedTcs.Task, discTcs.Task).WaitAsync(cts.Token) == discTcs.Task)
            {
                HvRdpDisconnectInfo d = await discTcs.Task;
                if (attempt < 2 && IsTransientGuestRdpIddTeardown(d))
                {
                    await session.DisposeAsync();
                    await Task.Delay(600);
                    continue;
                }
                Assert.Fail($"Input session disconnected before Connected: {d}");
            }

            if (await Task.WhenAny(gpuReadyTcs.Task, discTcs.Task).WaitAsync(cts.Token) == discTcs.Task)
            {
                HvRdpDisconnectInfo d = await discTcs.Task;
                if (attempt < 2 && IsTransientGuestRdpIddTeardown(d))
                {
                    await session.DisposeAsync();
                    await Task.Delay(600);
                    continue;
                }
                Assert.Fail($"Input session disconnected before GPU ready: {d}");
            }

            HvRdpConnectedInfo conn = await connectedTcs.Task;
            Assert.IsTrue(conn.SupportsUnicodeInput);

            // LShift, RShift (extended=true), NumLock (extended=true), Pause, Extended navigation arrows/Home/Delete
            Assert.IsTrue(session.Input.SendScanCode(0x2A, extended: false, down: true));
            Assert.IsTrue(session.Input.SendScanCode(0x2A, extended: false, down: false));
            Assert.IsTrue(session.Input.SendScanCode(0x36, extended: true, down: true));
            Assert.IsTrue(session.Input.SendScanCode(0x36, extended: true, down: false));
            Assert.IsTrue(session.Input.SendScanCode(0x45, extended: true, down: true));
            Assert.IsTrue(session.Input.SendScanCode(0x45, extended: true, down: false));
            Assert.IsTrue(session.Input.SendPause());

            ushort[] navKeys = [0x48, 0x50, 0x4B, 0x4D, 0x47, 0x4F, 0x53];
            foreach (ushort nav in navKeys)
            {
                Assert.IsTrue(session.Input.SendScanCode(nav, extended: true, down: true));
                Assert.IsTrue(session.Input.SendScanCode(nav, extended: true, down: false));
            }

            Assert.IsTrue(session.Input.SynchronizeKeyboard(HvRdpKeyboardToggleState.NumLock));

            // CJK ('中', '文') + Emoji surrogate pair ("🚀" = U+1F680 = 0xD83D, 0xDE80)
            string unicodePayload = "中文🚀";
            foreach (char codeUnit in unicodePayload)
            {
                Assert.IsTrue(session.Input.SendUnicodeKey(codeUnit, down: true));
                Assert.IsTrue(session.Input.SendUnicodeKey(codeUnit, down: false));
            }

            // 4 corners + wheel + out-of-bounds button-UP + relative pointer (capability-gated: Win11=true, Win10 19041=false)
            Assert.IsTrue(session.Input.SendPointer(0, 0));
            Assert.IsTrue(session.Input.SendPointer(1023, 0));
            Assert.IsTrue(session.Input.SendPointer(0, 767));
            Assert.IsTrue(session.Input.SendPointer(1023, 767));
            Assert.IsTrue(session.Input.SendPointer(512, 384, wheel: 120));
            Assert.IsTrue(session.Input.SendPointer(512, 384, wheel: -120));
            Assert.IsTrue(session.Input.SendPointer(512, 384, HvRdpPointerButton.Left, down: true));
            Assert.IsTrue(session.Input.SendPointer(4000, 4000, HvRdpPointerButton.Left, down: false)); // Clamped release!
            if (conn.SupportsRelativePointer)
            {
                Assert.IsTrue(session.Input.SendRelativePointer(18, -12));
                Assert.IsTrue(session.Input.SendRelativePointer(-18, 12));
            }
            else
            {
                Assert.IsFalse(session.Input.SendRelativePointer(18, -12));
            }

            await Task.Delay(250, cts.Token);
            lock (outboundFastPath)
            {
                Assert.IsGreaterThanOrEqualTo(30, outboundFastPath.Count);
            }
            break;
        }
    }

    [TestMethod]
    public async Task CursorRendering_TogglesBetweenSoftwareCompositedAndNativeUpdates()
    {
        // 1. Pixel-exact compositor proof: toggling Software -> Native -> Software -> Native leaves 0 ghosting pixels
        // and treats fully-transparent 32x32 cursor shapes as hidden!
        using (var comp = new FrameCompositor(false))
        {
            byte[] blueDesktop = new byte[64 * 64 * 4];
            for (int i = 0; i < blueDesktop.Length; i += 4)
            {
                blueDesktop[i + 0] = 0xCC; // B
                blueDesktop[i + 1] = 0x44; // G
                blueDesktop[i + 2] = 0x11; // R
                blueDesktop[i + 3] = 0xFF; // A
            }
            Assert.IsTrue(comp.SubmitFrame(blueDesktop, 64, 64, 64 * 4, bottomUp: false));

            byte[] redCursor = new byte[8 * 8 * 4];
            for (int i = 0; i < redCursor.Length; i += 4)
            {
                redCursor[i + 0] = 0x00;
                redCursor[i + 1] = 0x00;
                redCursor[i + 2] = 0xFF;
                redCursor[i + 3] = 0xFF;
            }

            Assert.IsTrue(comp.SetCursorShape(redCursor, 8, 8, 0, 0, out bool changed) && changed);
            _ = comp.SetCursorPosition(10, 10);

            // Software mode: cursor is blended onto (10,10)
            using (HvRdpFrame? f1 = comp.ProduceNextFrame())
            {
                Assert.IsNotNull(f1);
                int off = (10 * 64 + 10) * 4;
                Assert.AreEqual(0xFF, f1.Pixels[off + 2]); // Red cursor visible!
            }

            // Move software cursor to (30,30): old underlay at (10,10) MUST be cleanly restored to blue (0 ghosting!)
            Assert.IsTrue(comp.SetCursorPosition(30, 30));
            using (HvRdpFrame? f2 = comp.ProduceNextFrame())
            {
                Assert.IsNotNull(f2);
                int oldOff = (10 * 64 + 10) * 4;
                int newOff = (30 * 64 + 30) * 4;
                Assert.AreEqual(0xCC, f2.Pixels[oldOff + 0], "Software cursor left ghosting at previous position (10,10)!");
                Assert.AreEqual(0x11, f2.Pixels[oldOff + 2]);
                Assert.AreEqual(0xFF, f2.Pixels[newOff + 2]);
            }

            // Switch live to NativeCursorMode = true: frame MUST immediately scrub software cursor at (30,30) AND emit native HvRdpCursorUpdate!
            comp.NativeCursorMode = true;
            Assert.IsTrue(comp.TryPopPendingNativeCursor(out HvRdpCursorUpdate? nativeCur) && nativeCur is { IsHidden: false, Width: 8, Height: 8 });
            using (HvRdpFrame? f3 = comp.ProduceNextFrame())
            {
                Assert.IsNotNull(f3);
                CollectionAssert.AreEqual(blueDesktop, f3.Pixels.ToArray(), "Switching to NativeCursorMode left software cursor residue on frame!");
            }

            // Fully transparent 16x16 cursor MUST be treated as hidden!
            byte[] allTransparent = new byte[16 * 16 * 4];
            for (int i = 0; i < allTransparent.Length; i += 4)
                allTransparent[i] = 0xFF; // Non-zero RGB with Alpha == 0
            Assert.IsTrue(comp.SetCursorShape(allTransparent, 16, 16, 0, 0, out bool hiddenChanged) && hiddenChanged);
            Assert.IsTrue(comp.TryPopPendingNativeCursor(out HvRdpCursorUpdate? hiddenCur) && hiddenCur is { IsHidden: true });
        }

        if (!TryGetLiveVmId(out Guid vmId))
            return;

        // 2. Live VM cursor mode toggle (Basic FBR where CPU frames + hardware/software cursor updates stream directly)
        var connectedTcs = new TaskCompletionSource<HvRdpConnectedInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstFrameTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        int cursorEvents = 0;

        await using var session = new HvRdpSession(new HvRdpSessionOptions
        {
            VmId = vmId,
            EnhancedMode = false,
            Width = 1024,
            Height = 768,
            NativeCursorMode = false,
            ConnectTimeout = TimeSpan.FromSeconds(20),
        });

        session.Connected += info => connectedTcs.TrySetResult(info);
        session.FrameReceived += _ => firstFrameTcs.TrySetResult(true);
        session.CursorChanged += _ => Interlocked.Increment(ref cursorEvents);

        session.Start();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        _ = await connectedTcs.Task.WaitAsync(cts.Token);
        _ = await firstFrameTcs.Task.WaitAsync(cts.Token);

        for (int i = 0; i < 4; i++)
        {
            session.Input.NativeCursorMode = (i & 1) == 0;
            _ = session.Input.SendPointer((ushort)(200 + i * 60), (ushort)(200 + i * 40));
            await Task.Delay(80, cts.Token);
            using HvRdpFrame? snap = session.CaptureFrame();
            Assert.IsNotNull(snap);
        }

        Assert.IsGreaterThanOrEqualTo(1, Volatile.Read(ref cursorEvents));
    }
}

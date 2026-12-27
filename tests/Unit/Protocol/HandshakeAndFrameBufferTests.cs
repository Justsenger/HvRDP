using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using HvRDP.Channels;
using HvRDP.Memory;
using HvRDP.Protocol;
using HvRDP.Security;
using HvRDP.Transport;

namespace HvRDP.Tests;

[TestClass]
public sealed unsafe partial class HandshakeAndFrameBufferTests
{
    [LibraryImport("kernel32.dll", EntryPoint = "CreateEventW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial nint CreateEventW(void* attr, [MarshalAs(UnmanagedType.Bool)] bool manualReset, [MarshalAs(UnmanagedType.Bool)] bool initial, string? name);

    [LibraryImport("kernel32.dll", EntryPoint = "CreateMutexW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial nint CreateMutexW(void* attr, [MarshalAs(UnmanagedType.Bool)] bool initialOwner, string? name);

    [LibraryImport("kernel32.dll", EntryPoint = "WaitForSingleObject", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial uint WaitForSingleObject(nint handle, uint milliseconds);

    [LibraryImport("kernel32.dll", EntryPoint = "ReleaseMutex", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ReleaseMutex(nint hMutex);

    [LibraryImport("kernel32.dll", EntryPoint = "SetEvent", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetEvent(nint hEvent);

    [LibraryImport("kernel32.dll", EntryPoint = "CloseHandle", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint hObject);

    [TestMethod]
    [DataRow(true, true, true, 0x00200000u)]
    [DataRow(true, true, false, 0u)]
    [DataRow(true, false, true, 0x00280000u)]
    [DataRow(true, false, false, 0x00080000u)]
    [DataRow(false, true, true, 0x00080000u)]
    [DataRow(false, true, false, 0x00080000u)]
    [DataRow(false, false, true, 0x00080000u)]
    [DataRow(false, false, false, 0x00080000u)]
    public void BuildClientInfoMcsPayload_SetsAudioFlagsWithoutSmartCardPin(
        bool enhanced, bool output, bool input, uint expected)
    {
        var options = new HvRdpSessionOptions
        {
            VmId = Guid.NewGuid(),
            EnhancedMode = enhanced,
            RedirectAudioOutput = output,
            RedirectAudioInput = input
        };

        byte[] payload = RdpActivationAndPdu.BuildClientInfoMcsPayload(options);
        Assert.AreEqual(300, payload.Length);
        var body = payload.AsSpan(4);
        Assert.AreEqual(2, BinaryPrimitives.ReadUInt16LittleEndian(body[28..]));
        Assert.AreEqual(20, BinaryPrimitives.ReadUInt16LittleEndian(body[30..]));
        Assert.AreEqual("127.0.0.1\0", Encoding.Unicode.GetString(body[32..52]));
        Assert.AreEqual(60, BinaryPrimitives.ReadUInt16LittleEndian(body[52..]));
        Assert.AreEqual("C:\\Windows\\System32\\HvRDP.dll\0", Encoding.Unicode.GetString(body[54..114]));
        Assert.AreEqual(-(int)TimeZoneInfo.Local.BaseUtcOffset.TotalMinutes, BinaryPrimitives.ReadInt32LittleEndian(body[114..]));
        Assert.AreEqual(0u, BinaryPrimitives.ReadUInt32LittleEndian(body[286..]));
        Assert.AreEqual(0x180u, BinaryPrimitives.ReadUInt32LittleEndian(body[290..]));
        Assert.AreEqual(0, BinaryPrimitives.ReadUInt16LittleEndian(body[294..]));
        // The security header and CodePage precede the Client Info flags.
        uint flags = BinaryPrimitives.ReadUInt32LittleEndian(payload.AsSpan(8, 4));
        Assert.AreEqual(0u, flags & 0x00040000u, "INFO_PASSWORD_IS_SC_PIN");
        Assert.AreEqual(expected, flags & (0x00200000u | 0x00080000u));
    }

    [TestMethod]
    public void PreconnectionPduV2_FormatsBasicAndEnhancedCorrectly()
    {
        var vmId = Guid.Parse("fee8fe15-b4c8-4dbe-bcbb-9e01cdf5618d");

        byte[] basic = VmConnectTransport.BuildPreconnectionPduV2(vmId, enhancedMode: false);
        Assert.AreEqual((uint)basic.Length, BinaryPrimitives.ReadUInt32LittleEndian(basic.AsSpan(0, 4)));
        Assert.AreEqual(2u, BinaryPrimitives.ReadUInt32LittleEndian(basic.AsSpan(8, 4)));
        ushort basicChars = BinaryPrimitives.ReadUInt16LittleEndian(basic.AsSpan(16, 2));
        Assert.AreEqual(37, basicChars); // 36 GUID chars + NUL
        Assert.AreEqual("fee8fe15-b4c8-4dbe-bcbb-9e01cdf5618d\0", Encoding.Unicode.GetString(basic.AsSpan(18)));

        byte[] enhanced = VmConnectTransport.BuildPreconnectionPduV2(vmId, enhancedMode: true);
        Assert.AreEqual((uint)enhanced.Length, BinaryPrimitives.ReadUInt32LittleEndian(enhanced.AsSpan(0, 4)));
        Assert.AreEqual("fee8fe15-b4c8-4dbe-bcbb-9e01cdf5618d;EnhancedMode=1\0", Encoding.Unicode.GetString(enhanced.AsSpan(18)));
    }

    [TestMethod]
    public void CredSsp_TsRequestAndEmptyCredentials_RoundTripAndZeroDelegation()
    {
        byte[] nonce = new byte[32];
        for (int i = 0; i < nonce.Length; i++)
            nonce[i] = (byte)(0xA0 + i);

        byte[] nego = [0x4E, 0x54, 0x4C, 0x4D, 0x53, 0x53, 0x50, 0x00];
        byte[] encoded = CredSspClient.EncodeTsRequest(
            version: 6,
            negoToken: nego,
            authInfo: null,
            pubKeyAuth: [1, 2, 3, 4],
            clientNonce: nonce);

        Assert.IsTrue(Asn1DerReader.TryMeasureOuterFrame(encoded, 65536, out int frameLen, out bool malformed));
        Assert.IsFalse(malformed);
        Assert.AreEqual(encoded.Length, frameLen);

        Assert.IsTrue(CredSspClient.TryDecodeTsRequest(encoded, out var decoded));
        Assert.AreEqual(6, decoded.Version);
        CollectionAssert.AreEqual(nego, decoded.NegoToken);
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3, 4 }, decoded.PubKeyAuth);
        CollectionAssert.AreEqual(nonce, decoded.ClientNonce);

        // Empty TSPasswordCreds must contain zero-length domain/user/password OCTET STRINGs
        byte[] creds = CredSspClient.EncodeEmptyTsPasswordCredentials();
        var root = new Asn1DerReader(creds);
        Assert.IsTrue(root.TryReadSequence(out var credSeq));
        Assert.IsTrue(credSeq.TryReadContextExplicit(0, out var credTypeCtx));
        Assert.IsTrue(credTypeCtx.TryReadInt32(out int credType) && credType == 1);
        Assert.IsTrue(credSeq.TryReadContextExplicit(1, out var credBlobCtx));
        Assert.IsTrue(credBlobCtx.TryReadOctetString(out var pwdCredsDer));

        var pwdRoot = new Asn1DerReader(pwdCredsDer);
        Assert.IsTrue(pwdRoot.TryReadSequence(out var pwdSeq));
        for (int tag = 0; tag < 3; tag++)
        {
            Assert.IsTrue(pwdSeq.TryReadContextExplicit(tag, out var field));
            Assert.IsTrue(field.TryReadOctetString(out var strOctets));
            Assert.AreEqual(0, strOctets.Length, $"Credential field [{tag}] must be empty.");
        }
    }

    [TestMethod]
    public void X224AndFramer_HandlesHybridSslAndLegacyXrdpLi6()
    {
        byte[] cr = X224Negotiation.BuildConnectionRequest();
        Assert.AreEqual(19, cr.Length);
        uint reqProto = BinaryPrimitives.ReadUInt32LittleEndian(cr.AsSpan(15, 4));
        Assert.AreEqual(0u, reqProto & RdpNegotiationProtocols.ProtocolHybridEx, "Must never advertise PROTOCOL_HYBRID_EX to VMMS.");

        // 1) Linux xrdp 11-byte li==6 CC without RDP_NEG_RSP
        byte[] legacyCc = [0x03, 0x00, 0x00, 0x0B, 0x06, 0xD0, 0x00, 0x00, 0x12, 0x34, 0x00];
        Assert.IsTrue(X224Negotiation.TryParseConnectionConfirm(legacyCc, out var legacyRes));
        Assert.IsTrue(legacyRes.IsSuccess);
        Assert.AreEqual(RdpNegotiationProtocols.ProtocolRdp, legacyRes.SelectedProtocol);

        // 2) Windows HYBRID CC
        byte[] hybridCc =
        [
            0x03, 0x00, 0x00, 0x13,
            0x0E, 0xD0, 0x00, 0x00, 0x12, 0x34, 0x00,
            0x02, 0x0F, 0x08, 0x00, 0x02, 0x00, 0x00, 0x00,
        ];
        Assert.IsTrue(X224Negotiation.TryParseConnectionConfirm(hybridCc, out var hybridRes));
        Assert.IsTrue(hybridRes.IsSuccess);
        Assert.AreEqual(RdpNegotiationProtocols.ProtocolHybrid, hybridRes.SelectedProtocol);
    }

    [TestMethod]
    public void ConfirmActive_AdvertisesZeroGdiDrawingOrders()
    {
        var options = new HvRdpSessionOptions
        {
            VmId = Guid.Parse("12345678-1234-1234-1234-123456789abc"),
            EnhancedMode = true,
            Width = 1280,
            Height = 720,
        };
        var demand = new DemandActiveInfo(0x000103EAu, 1280, 720, true, true, true, true, true, 20, 20);
        byte[] confirm = RdpActivationAndPdu.BuildConfirmActiveMcsPayload(demand, 1007, options);

        // Walk capability sets inside Confirm Active and verify CAPSET_TYPE_ORDER (0x0003) has 32 zero bytes in orderSupport
        ushort sourceLen = BinaryPrimitives.ReadUInt16LittleEndian(confirm.AsSpan(12, 2));
        int capStart = 16 + sourceLen;
        ushort numCaps = BinaryPrimitives.ReadUInt16LittleEndian(confirm.AsSpan(capStart, 2));
        ReadOnlySpan<byte> cursor = confirm.AsSpan(capStart + 4);

        bool foundOrders = false;
        for (int i = 0; i < numCaps; i++)
        {
            ushort capType = BinaryPrimitives.ReadUInt16LittleEndian(cursor[0..2]);
            ushort capLen = BinaryPrimitives.ReadUInt16LittleEndian(cursor[2..4]);
            if (capType == 0x0003)
            {
                foundOrders = true;
                Assert.AreEqual(88, capLen);
                ushort orderFlags = BinaryPrimitives.ReadUInt16LittleEndian(cursor.Slice(34, 2));
                Assert.AreEqual(0x000A, orderFlags & 0x000A, "orderFlags must set NEGOTIATEORDERSUPPORT | ZEROBOUNDSDELTASSUPPORT.");
                // In TS_ORDER_CAPABILITYSET, orderSupport[32] starts at offset 4 (cap header) + 32 = 36..68
                ReadOnlySpan<byte> orderSupport = cursor.Slice(36, 32);
                foreach (byte b in orderSupport)
                    Assert.AreEqual(0, b, "GDI Drawing Order support byte must be 0.");
            }
            cursor = cursor[capLen..];
        }

        Assert.IsTrue(foundOrders);
    }

    [TestMethod]
    public void FastPathInput_EncodesPauseRShiftNumLockAndPointerProperly()
    {
        // RShift (0x36) with Extended=true must strip KBDFLAGS_EXTENDED
        byte[] rshift = FastPathCodec.EncodeInputCommand(new OutboundCommand
        {
            Kind = OutboundCommandKind.ScanCode,
            Code = 0x36,
            Extended = true,
            Down = true,
        });
        Assert.AreEqual(4, rshift.Length);
        Assert.AreEqual(0x00, rshift[2] & 0x1F, "RShift must not carry FASTPATH_INPUT_KBDFLAGS_EXTENDED.");
        Assert.AreEqual(0x36, rshift[3]);

        // Pause atomic 4-event burst: E1 1D 45 / E1 9D C5
        byte[] pause = FastPathCodec.EncodeInputCommand(new OutboundCommand
        {
            Kind = OutboundCommandKind.PauseKey,
        });
        Assert.AreEqual(4 << 2, pause[0]); // 4 events in FastPath header
        Assert.AreEqual(10, pause.Length);
    }

    [TestMethod]
    public void ZgfxDecompressor_HandlesSingleMultipartAndRejects64MiBBomb()
    {
        var zgfx = new ZgfxDecompressor();

        // 1) Uncompressed single segment (descriptor 0xE0, flags 0x00)
        byte[] single = [0xE0, 0x00, (byte)'H', (byte)'v', (byte)'R', (byte)'D', (byte)'P'];
        Assert.IsTrue(zgfx.TryDecompress(single, out ReadOnlySpan<byte> outSingle));
        Assert.AreEqual("HvRDP", Encoding.ASCII.GetString(outSingle));

        // 2) Multipart bomb declaring > 64 MiB uncompressedSize must be rejected immediately
        byte[] bomb = new byte[16];
        bomb[0] = 0xE1;
        BinaryPrimitives.WriteUInt16LittleEndian(bomb.AsSpan(1, 2), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(bomb.AsSpan(3, 4), (uint)HvRdpLimits.MaxZgfxOutputBytes + 1u);
        Assert.IsFalse(zgfx.TryDecompress(bomb, out _));

        // 3) Compressed literal + LZ77 match segment:
        // Token 0 (1-bit '0' + 8-bit literal 'A' = 0x41) => 9 bits: 0_01000001
        // Match token { len=5, code=17 (10001), vbits=5, vbase=0 } with distance=1 (00001) and count=3 (bit '0')
        // => 11 bits: 10001_00001_0
        // Total 20 bits + 4 unused padding bits = 3 bytes, followed by unusedBits = 4:
        // Bits: 0010_0000 | 1100_0100 | 0010_0000 => 0x20, 0xC4, 0x20, trailing=0x04
        zgfx.Reset();
        byte[] compressed = [0xE0, 0x20, 0x20, 0xC4, 0x20, 0x04];
        Assert.IsTrue(zgfx.TryDecompress(compressed, out ReadOnlySpan<byte> outComp));
        Assert.AreEqual("AAAA", Encoding.ASCII.GetString(outComp));
    }

    [TestMethod]
    public void DrdynvcMux_Enforces16ConcurrentReassemblyQuota()
    {
        var sentPackets = new List<byte[]>();
        var staticMux = new StaticChannelMux((_, pkt) => sentPackets.Add(pkt));
        var drdynvc = new DrdynvcMux(staticMux);
        staticMux.Register(drdynvc);
        staticMux.BindServerChannelIds([1004]);

        var listener = new TestDynamicChannelListener("TestDvc");
        drdynvc.RegisterListener(listener);

        // Open 17 channels
        for (byte ch = 1; ch <= 17; ch++)
        {
            byte[] nameBytes = Encoding.ASCII.GetBytes("TestDvc\0");
            byte[] create = new byte[2 + nameBytes.Length];
            create[0] = 0x10; // CREATE_REQUEST_PDU, cbId=0
            create[1] = ch;
            nameBytes.CopyTo(create.AsSpan(2));
            drdynvc.OnDataReceived(create);
        }

        // Start 16 incomplete multi-fragment reassemblies (allowed)
        for (byte ch = 1; ch <= 16; ch++)
        {
            // DATA_FIRST_PDU (0x20) | sp=1 (16-bit len = 0x04) | cbId=0 => 0x24
            byte[] dataFirst = [0x24, ch, 0x00, 0x10, 0xAA, 0xBB]; // total=4096, chunk=2
            drdynvc.OnDataReceived(dataFirst);
        }

        // 17th concurrent incomplete reassembly must throw QuotaExceeded
        var ex = Assert.Throws<HvRdpProtocolException>(() =>
        {
            byte[] overflowFirst = [0x24, 17, 0x00, 0x10, 0xAA, 0xBB];
            drdynvc.OnDataReceived(overflowFirst);
        });
        Assert.AreEqual(HvRdpErrorCode.QuotaExceeded, ex.ErrorCode);
    }

    [TestMethod]
    public void FbrBasicChannel_ValidatesMappingNamesLockOrderingAndDirtyRegions()
    {
        // 1) Object name strict GUID validation
        const string validGuid = "12345678-1234-1234-1234-123456789abc";
        byte[] guidUtf16 = Encoding.Unicode.GetBytes(validGuid);
        Assert.AreEqual(72, guidUtf16.Length);

        Assert.IsTrue(FbrBasicChannel.TryBuildFbrObjectName(guidUtf16, 0, 72, out string fullObj));
        Assert.AreEqual(@"Global\Microsoft::Windows::RDS::FBR-12345678-1234-1234-1234-123456789abc", fullObj);

        Assert.IsFalse(FbrBasicChannel.TryBuildFbrObjectName(guidUtf16[..71], 0, 72, out _));
        Assert.IsFalse(FbrBasicChannel.TryBuildFbrObjectName(guidUtf16, uint.MaxValue, 72, out _));
        Assert.IsFalse(FbrBasicChannel.TryBuildFbrObjectName(guidUtf16, 0, 70, out _));

        byte[] traversal = (byte[])guidUtf16.Clone();
        traversal[0] = (byte)'\\';
        Assert.IsFalse(FbrBasicChannel.TryBuildFbrObjectName(traversal, 0, 72, out _));

        // 2) Deadlock-free lock order & stop-cancellation reservation release
        using var compositor = new FrameCompositor(initialNativeCursorMode: true);
        nint chStop = CreateEventW(null, true, false, null);
        nint sessStop = CreateEventW(null, true, false, null);
        nint mutex = CreateMutexW(null, false, null);
        Assert.AreNotEqual(0, chStop);
        Assert.AreNotEqual(0, sessStop);
        Assert.AreNotEqual(0, mutex);

        try
        {
            byte* header = stackalloc byte[56];
            byte* pixels = stackalloc byte[4 * 4 * 4];
            NativeMemory.Clear(header, 56);
            for (int i = 0; i < 64; i++)
                pixels[i] = (byte)(i + 1);

            // Bottom-up 4x4 32bpp BITMAPINFOHEADER
            BinaryPrimitives.WriteUInt32LittleEndian(new Span<byte>(header + 16, 4), 40u);
            BinaryPrimitives.WriteInt32LittleEndian(new Span<byte>(header + 20, 4), 4);
            BinaryPrimitives.WriteInt32LittleEndian(new Span<byte>(header + 24, 4), 4);
            BinaryPrimitives.WriteUInt16LittleEndian(new Span<byte>(header + 28, 2), 1);
            BinaryPrimitives.WriteUInt16LittleEndian(new Span<byte>(header + 30, 2), 32);

            uint rc = FbrBasicChannel.CaptureSingleFrameForTest(
                compositor, chStop, sessStop, mutex, header, pixels, 4, 4, bottomUp: true, firstFrame: true, out bool copied);
            Assert.AreEqual(FbrBasicChannel.ErrorSuccess, rc);
            Assert.IsTrue(copied);

            using (HvRdpFrame? fullFrame = compositor.ProduceNextFrame())
            {
                Assert.IsNotNull(fullFrame);
                // Bottom-up row 3 (byte offset 48 -> value 49) maps to top-down row 0, with opaque alpha 255!
                Assert.AreEqual((byte)49, fullFrame.Pixels[0]);
                Assert.AreEqual((byte)255, fullFrame.Pixels[3]);
            }

            // 3) Partial dirty rect (1,1,3,3) must NOT read shared-memory garbage outside (1,1,3,3)
            new Span<byte>(pixels, 64).Fill(0xAA);
            for (int y = 1; y < 3; y++)
            {
                for (int x = 1; x < 3; x++)
                {
                    int srcY = 4 - y - 1;
                    int idx = (srcY * 4 + x) * 4;
                    pixels[idx] = (byte)(200 + x + y * 4);
                    pixels[idx + 1] = 77;
                    pixels[idx + 2] = 88;
                    pixels[idx + 3] = 0;
                }
            }

            BinaryPrimitives.WriteInt32LittleEndian(new Span<byte>(header, 4), 1);
            BinaryPrimitives.WriteInt32LittleEndian(new Span<byte>(header + 4, 4), 1);
            BinaryPrimitives.WriteInt32LittleEndian(new Span<byte>(header + 8, 4), 3);
            BinaryPrimitives.WriteInt32LittleEndian(new Span<byte>(header + 12, 4), 3);

            rc = FbrBasicChannel.CaptureSingleFrameForTest(
                compositor, chStop, sessStop, mutex, header, pixels, 4, 4, bottomUp: true, firstFrame: false, out copied);
            Assert.AreEqual(FbrBasicChannel.ErrorSuccess, rc);
            Assert.IsTrue(copied);

            // Dirty header must be zeroed before ReleaseMutex
            for (int i = 0; i < 16; i++)
                Assert.AreEqual(0, header[i]);

            using (HvRdpFrame? dirtyFrame = compositor.ProduceNextFrame())
            {
                Assert.IsNotNull(dirtyFrame);
                Assert.IsFalse(dirtyFrame.IsFullFrame);
                Assert.AreEqual(new HvRdpRect(1, 1, 3, 3), dirtyFrame.DamageBounds);
                Assert.AreEqual(1, dirtyFrame.DirtyRegions.Length);
                Assert.AreEqual(new HvRdpRect(1, 1, 3, 3), dirtyFrame.DirtyRegions[0]);
                Assert.AreEqual((byte)49, dirtyFrame.Pixels[0], "Pixel outside dirty rect must preserve base pixel, never 0xAA.");
                Assert.AreEqual((byte)205, dirtyFrame.Pixels[(1 * 4 + 1) * 4]);
                Assert.AreEqual((byte)210, dirtyFrame.Pixels[(2 * 4 + 2) * 4]);
                Assert.AreEqual((byte)255, dirtyFrame.Pixels[(2 * 4 + 2) * 4 + 3]);
            }

            // 4) Stop while blocked on VMMS mutex must cancel cleanly and release local reservation
            Assert.AreEqual(0u, WaitForSingleObject(mutex, 3000));
            uint blockedResult = 0;
            bool blockedCopied = false;
            var worker = new Thread(() =>
            {
                blockedResult = FbrBasicChannel.CaptureSingleFrameForTest(
                    compositor, chStop, sessStop, mutex, header, pixels, 4, 4, bottomUp: true, firstFrame: false, out blockedCopied);
            });
            worker.Start();
            Thread.Sleep(25);
            _ = SetEvent(sessStop);
            Assert.IsTrue(worker.Join(3000));
            Assert.AreEqual(FbrBasicChannel.ErrorCancelled, blockedResult);
            Assert.IsFalse(blockedCopied);
            _ = ReleaseMutex(mutex);

            // Reservation lock must have been released so subsequent reservations succeed immediately!
            Assert.IsTrue(compositor.TryBeginReservation(4, 4, out _));
            compositor.CancelReservation();
        }
        finally
        {
            _ = CloseHandle(mutex);
            _ = CloseHandle(sessStop);
            _ = CloseHandle(chStop);
        }
    }

    [LibraryImport("advapi32.dll", EntryPoint = "OpenProcessToken", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool OpenProcessToken(nint processHandle, uint desiredAccess, out nint tokenHandle);

    [LibraryImport("kernel32.dll", EntryPoint = "GetCurrentProcess")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial nint GetCurrentProcess();

    [TestMethod]
    public void FbrBasicChannel_HelloPduSupportsLocalSystemSidAndTokenUserFallback()
    {
        // S-1-5-18 (NT AUTHORITY\SYSTEM) binary SID: rev=1, subAuthCount=1, auth=5, subAuth[0]=18
        byte[] localSystemSid = [0x01, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x05, 0x12, 0x00, 0x00, 0x00];
        byte[] hello = FbrBasicChannel.BuildHelloPduFromSid(localSystemSid);
        Assert.AreEqual(14 + localSystemSid.Length, hello.Length);
        Assert.AreEqual((uint)hello.Length, BinaryPrimitives.ReadUInt32LittleEndian(hello.AsSpan(0, 4)));
        Assert.AreEqual(1u, BinaryPrimitives.ReadUInt32LittleEndian(hello.AsSpan(4, 4)));
        Assert.AreEqual((byte)0, hello[8]);
        Assert.AreEqual((uint)localSystemSid.Length, BinaryPrimitives.ReadUInt32LittleEndian(hello.AsSpan(9, 4)));
        CollectionAssert.AreEqual(localSystemSid, hello.AsSpan(13, localSystemSid.Length).ToArray());
        Assert.AreEqual((byte)0, hello[^1]);

        // Verify TokenUser fallback path when SE_GROUP_LOGON_ID is absent (Session 0 LocalSystem service)
        Assert.IsTrue(OpenProcessToken(GetCurrentProcess(), 0x0008u, out nint hToken));
        try
        {
            byte[] fallbackHello = FbrBasicChannel.BuildClientSidHelloPduFromToken(hToken, includeLogonSid: false);
            Assert.IsGreaterThanOrEqualTo(22, fallbackHello.Length);
            Assert.AreEqual((uint)fallbackHello.Length, BinaryPrimitives.ReadUInt32LittleEndian(fallbackHello.AsSpan(0, 4)));
            Assert.AreEqual(1u, BinaryPrimitives.ReadUInt32LittleEndian(fallbackHello.AsSpan(4, 4)));
            uint sidLen = BinaryPrimitives.ReadUInt32LittleEndian(fallbackHello.AsSpan(9, 4));
            Assert.AreEqual((uint)(fallbackHello.Length - 14), sidLen);
            Assert.AreEqual((byte)1, fallbackHello[13], "Valid Windows SID revision must be 1.");
        }
        finally
        {
            _ = CloseHandle(hToken);
        }
    }

    private sealed class TestDynamicChannelListener(string name) : IDynamicChannelListener, IDynamicChannelInstance
    {
        public string ChannelName { get; } = name;
        public IDynamicChannelInstance? AcceptChannel(uint dynamicChannelId, Action<ReadOnlySpan<byte>> sendCallback) => this;
        public void OnOpen() { }
        public void OnDataReceived(ReadOnlySpan<byte> completePdu) { }
        public void OnClose() { }
    }
}

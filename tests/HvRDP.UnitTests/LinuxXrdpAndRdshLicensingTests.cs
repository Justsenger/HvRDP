using System.Buffers;
using System.Buffers.Binary;
using System.Numerics;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using HvRDP.Channels;
using HvRDP.Graphics.D3D11;
using HvRDP.Memory;
using HvRDP.Protocol;
using HvRDP.Security;
using HvRDP.Transport;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace HvRDP.UnitTests;

/// <summary>
/// Unit verification for:
/// <list type="number">
/// <item><c>TS_SECURITY_HEADER.flagsHi</c> non-zero tolerance (<c>MS-RDPBCGR §2.2.8.1.1.2.1</c>) against real <c>xrdp 0.9.24</c> wire headers.</item>
/// <item>Full <c>MS-RDPELE</c> client licensing state machine (<c>0x01 → 0x13 → 0x02 → 0x15 → 0x03/0x04/0xFF</c>) across Proprietary <c>RSA1</c>, X.509, and <c>SC_SECURITY</c> fallback certificates.</item>
/// <item><c>RDPGFX V112+</c> <c>HevcEnable</c> capability advertisement in <see cref="HvRdpQualityMode.Balanced"/> and <see cref="HvRdpQualityMode.FrameRate"/>.</item>
/// </list>
/// </summary>
[TestClass]
public sealed class LinuxXrdpAndRdshLicensingTests
{
    /// <summary>
    /// Exact 322-byte <c>SLOWPATH_IO</c> packet captured from live <c>Ubuntu 24.04.5 + xrdp 0.9.24</c> (<c>linux-tls.hvcap</c> &amp; <c>linux-rdp-high.hvcap</c>),
    /// featuring <c>secFlags = 0x0080 (SEC_LICENSE_PKT)</c> and non-zero <c>secFlagsHi = 0x013E</c>.
    /// </summary>
    internal static ReadOnlySpan<byte> CapturedXrdp0924LicenseRequestIo =>
    [
        0x80, 0x00, 0x3E, 0x01, 0x01, 0x02, 0x3E, 0x01, 0x7B, 0x3C, 0x31, 0xA6, 0xAE, 0xE8, 0x74, 0xF6,
        0xB4, 0xA5, 0x03, 0x90, 0xE7, 0xC2, 0xC7, 0x39, 0xBA, 0x53, 0x1C, 0x30, 0x54, 0x6E, 0x90, 0x05,
        0xD0, 0x05, 0xCE, 0x44, 0x18, 0x91, 0x83, 0x81, 0x00, 0x00, 0x04, 0x00, 0x2C, 0x00, 0x00, 0x00,
        0x4D, 0x00, 0x69, 0x00, 0x63, 0x00, 0x72, 0x00, 0x6F, 0x00, 0x73, 0x00, 0x6F, 0x00, 0x66, 0x00,
        0x74, 0x00, 0x20, 0x00, 0x43, 0x00, 0x6F, 0x00, 0x72, 0x00, 0x70, 0x00, 0x6F, 0x00, 0x72, 0x00,
        0x61, 0x00, 0x74, 0x00, 0x69, 0x00, 0x6F, 0x00, 0x6E, 0x00, 0x00, 0x00, 0x08, 0x00, 0x00, 0x00,
        0x32, 0x00, 0x33, 0x00, 0x36, 0x00, 0x00, 0x00, 0x0D, 0x00, 0x04, 0x00, 0x01, 0x00, 0x00, 0x00,
        0x03, 0x00, 0xB8, 0x00, 0x01, 0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00,
        0x06, 0x00, 0x5C, 0x00, 0x52, 0x53, 0x41, 0x31, 0x48, 0x00, 0x00, 0x00, 0x00, 0x02, 0x00, 0x00,
        0x3F, 0x00, 0x00, 0x00, 0x01, 0x00, 0x01, 0x00, 0x01, 0xC7, 0xC9, 0xF7, 0x8E, 0x5A, 0x38, 0xE4,
        0x29, 0xC3, 0x00, 0x95, 0x2D, 0xDD, 0x4C, 0x3E, 0x50, 0x45, 0x0B, 0x0D, 0x9E, 0x2A, 0x5D, 0x18,
        0x63, 0x64, 0xC4, 0x2C, 0xF7, 0x8F, 0x29, 0xD5, 0x3F, 0xC5, 0x35, 0x22, 0x34, 0xFF, 0xAD, 0x3A,
        0xE6, 0xE3, 0x95, 0x06, 0xAE, 0x55, 0x82, 0xE3, 0xC8, 0xC7, 0xB4, 0xA8, 0x47, 0xC8, 0x50, 0x71,
        0x74, 0x29, 0x53, 0x89, 0x6D, 0x9C, 0xED, 0x70, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
        0x08, 0x00, 0x48, 0x00, 0xA8, 0xF4, 0x31, 0xB9, 0xAB, 0x4B, 0xE6, 0xB4, 0xF4, 0x39, 0x89, 0xD6,
        0xB1, 0xDA, 0xF6, 0x1E, 0xEC, 0xB1, 0xF0, 0x54, 0x3B, 0x5E, 0x3E, 0x6A, 0x71, 0xB4, 0xF7, 0x75,
        0xC8, 0x16, 0x2F, 0x24, 0x00, 0xDE, 0xE9, 0x82, 0x99, 0x5F, 0x33, 0x0B, 0xA9, 0xA6, 0x94, 0xAF,
        0xCB, 0x11, 0xC3, 0xF2, 0xDB, 0x09, 0x42, 0x68, 0x29, 0x56, 0x58, 0x01, 0x56, 0xDB, 0x59, 0x03,
        0x69, 0xDB, 0x7D, 0x37, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00,
        0x0E, 0x00, 0x0E, 0x00, 0x6D, 0x69, 0x63, 0x72, 0x6F, 0x73, 0x6F, 0x66, 0x74, 0x2E, 0x63, 0x6F,
        0x6D, 0x00,
    ];

    [TestMethod]
    public void BasicSecurityHeader_IgnoresNonZeroFlagsHi_AcrossTlsAndStandardRdpSecurity_WithoutShareControlCollision()
    {
        byte[] xrdpPacket = CapturedXrdp0924LicenseRequestIo.ToArray();
        var batch = new List<ParsedSlowPathPdu>(2);

        // 1. PROTOCOL_SSL / PROTOCOL_RDP(crypt_level=none): securityLayer == null, flagsHi == 0x013E
        Assert.IsTrue(RdpActivationAndPdu.TryParseSlowPathIoPayloads(
            xrdpPacket,
            expectBasicSecurityHeader: true,
            securityLayer: null,
            out bool isLicTls,
            batch));
        Assert.IsTrue(isLicTls);
        Assert.HasCount(1, batch);
        Assert.AreEqual(SlowPathDataPduKind.Licensing, batch[0].Kind);
        Assert.AreEqual(318, batch[0].UpdatePayload.Length);
        Assert.AreEqual(RdpClientLicensing.MsgLicenseRequest, batch[0].UpdatePayload.Span[0]);

        // 2. PROTOCOL_RDP(crypt_level=high): xrdp still sends unencrypted SEC_LICENSE_PKT with flagsHi == 0x013E!
        byte[] r1 = new byte[32];
        byte[] r2 = new byte[32];
        r1.AsSpan().Fill(0x11);
        r2.AsSpan().Fill(0x22);
        var clientSec = new StandardRdpSecurity(StandardRdpSecurity.EncryptionMethod128Bit, StandardRdpSecurity.EncryptionLevelHigh, r1, r2);

        Assert.IsTrue(RdpActivationAndPdu.TryParseSlowPathIoPayloads(
            xrdpPacket,
            expectBasicSecurityHeader: true,
            clientSec,
            out bool isLicRdpHigh,
            batch));
        Assert.IsTrue(isLicRdpHigh);
        Assert.HasCount(1, batch);
        Assert.AreEqual(SlowPathDataPduKind.Licensing, batch[0].Kind);
        Assert.AreEqual(318, batch[0].UpdatePayload.Length);

        // 3. Non-zero flagsHi (0xBEEF) on SEC_AUTODETECT_REQ & SEC_HEARTBEAT on both ioChannelId and MessageChannelId
        byte[] adWithFlagsHi = [0x00, 0x10, 0xEF, 0xBE, 0x06, 0x00, 0x07, 0x00, 0x01, 0x10];
        Assert.IsTrue(RdpActivationAndPdu.TryParseSlowPathIoPayloads(adWithFlagsHi, expectBasicSecurityHeader: true, securityLayer: null, out bool isLicAd, batch));
        Assert.IsFalse(isLicAd);
        Assert.HasCount(1, batch);
        Assert.AreEqual(SlowPathDataPduKind.AutoDetectRequest, batch[0].Kind);

        var ad = new RdpAutoDetect();
        Assert.IsTrue(ad.TryProcessMessageChannelPayload(adWithFlagsHi, securityLayer: null, nowTickMs: 10, out byte[]? rttRsp));
        CollectionAssert.AreEqual(new byte[] { 0x06, 0x01, 0x07, 0x00, 0x00, 0x00 }, rttRsp);

        byte[] hbWithFlagsHi = [0x00, 0x40, 0xAD, 0xDE, 0x00, 0xFF, 0x04, 0x04];
        Assert.IsTrue(RdpActivationAndPdu.TryParseSlowPathIoPayloads(hbWithFlagsHi, expectBasicSecurityHeader: true, securityLayer: null, out bool isLicHb, batch));
        Assert.IsFalse(isLicHb);
        Assert.IsEmpty(batch);

        // 4. ShareControl PDU whose totalLength happens to equal 0x1000 (4096 == SecAutodetectReq) must NOT be misclassified as AutoDetect
        byte[] shareData4096 = new byte[0x1000];
        BinaryPrimitives.WriteUInt16LittleEndian(shareData4096.AsSpan(0, 2), 0x1000);
        BinaryPrimitives.WriteUInt16LittleEndian(shareData4096.AsSpan(2, 2), 0x0017); // PDUTYPE_DATAPDU | TS_PROTOCOL_VERSION
        BinaryPrimitives.WriteUInt16LittleEndian(shareData4096.AsSpan(4, 2), 0x03EA);
        shareData4096[14] = 0x1F; // PDUTYPE2_SYNCHRONIZE
        Assert.IsTrue(RdpActivationAndPdu.TryParseSlowPathIoPayloads(shareData4096, expectBasicSecurityHeader: true, securityLayer: null, out bool isLic4096, batch));
        Assert.IsFalse(isLic4096);
        Assert.HasCount(1, batch);
        Assert.AreEqual(SlowPathDataPduKind.Synchronize, batch[0].Kind);
    }

    [TestMethod]
    public void MsRdpeleClientLicensing_Full4WayHandshake_ProprietaryRsa1_X509_FallbackCert_AndErrorAlertTransitions()
    {
        using RSA rsa = RSA.Create(1024);
        RSAParameters priv = rsa.ExportParameters(includePrivateParameters: true);
        byte[] propCertBlob = BuildProprietaryRsa1ServerCertBlob(priv);
        byte[] x509CertBlob = BuildX509ChainVersion2ServerCertBlob(rsa);

        // Exercise all 3 server certificate delivery variants: inline RSA1, inline X.509 v2, and empty inline falling back to SC_SECURITY
        (byte[] InlineCert, byte[] FallbackCert, byte FinalMsgType)[] variants =
        [
            (propCertBlob, [], RdpClientLicensing.MsgNewLicense),
            (x509CertBlob, [], RdpClientLicensing.MsgUpgradeLicense),
            ([], propCertBlob, RdpClientLicensing.MsgNewLicense),
        ];

        foreach (var (inlineCert, fallbackCert, finalMsgType) in variants)
        {
            var clientLic = new RdpClientLicensing(fallbackCert, clientMachineName: "HVRDP-HOST", clientUserName: "hvtest");

            byte[] serverRandom = new byte[32];
            for (int i = 0; i < 32; i++)
                serverRandom[i] = (byte)(0x40 + i);

            // Step 1: Server -> Client LICENSE_REQUEST (0x01) -> Client emits CLIENT_NEW_LICENSE_REQUEST (0x13)
            byte[] licReq = BuildServerLicenseRequestPdu(serverRandom, inlineCert);
            Assert.IsTrue(clientLic.TryProcessServerPacket(licReq, out byte[]? newLicReq, out bool done1));
            Assert.IsFalse(done1);
            Assert.IsNotNull(newLicReq);
            Assert.AreEqual(RdpClientLicensing.MsgNewLicenseRequest, newLicReq[0]);
            Assert.AreEqual((byte)(RdpClientLicensing.PreambleVersion30 | RdpClientLicensing.ExtendedErrorMsgSupported), newLicReq[1]);
            Assert.AreEqual((ushort)newLicReq.Length, BinaryPrimitives.ReadUInt16LittleEndian(newLicReq.AsSpan(2, 2)));

            // Mock server parses CLIENT_NEW_LICENSE_REQUEST (0x13) and RSA-private-decrypts PreMasterSecret!
            ReadOnlySpan<byte> s13 = newLicReq.AsSpan(4);
            Assert.AreEqual(RdpClientLicensing.KeyExchangeAlgRsa, BinaryPrimitives.ReadUInt32LittleEndian(s13[0..4]));
            Assert.AreEqual(RdpClientLicensing.PlatformIdWinNtPost52Microsoft, BinaryPrimitives.ReadUInt32LittleEndian(s13[4..8]));
            byte[] clientRandom = s13.Slice(8, 32).ToArray();
            s13 = s13[40..];

            ushort pmBlobType = BinaryPrimitives.ReadUInt16LittleEndian(s13[0..2]);
            ushort pmBlobLen = BinaryPrimitives.ReadUInt16LittleEndian(s13[2..4]);
            Assert.AreEqual(RdpClientLicensing.BbRandomBlob, pmBlobType);
            int modBytes = priv.Modulus!.Length;
            Assert.AreEqual(modBytes + 8, pmBlobLen);
            ReadOnlySpan<byte> encPreMaster = s13.Slice(4, modBytes);
            s13 = s13[(4 + pmBlobLen)..];

            // Verify ClientUserName ("hvtest\0") & ClientMachineName ("HVRDP-HOST\0")
            Assert.AreEqual(RdpClientLicensing.BbClientUserNameBlob, BinaryPrimitives.ReadUInt16LittleEndian(s13[0..2]));
            ushort uLen = BinaryPrimitives.ReadUInt16LittleEndian(s13[2..4]);
            Assert.AreEqual("hvtest\0", Encoding.ASCII.GetString(s13.Slice(4, uLen)));
            s13 = s13[(4 + uLen)..];
            Assert.AreEqual(RdpClientLicensing.BbClientMachineNameBlob, BinaryPrimitives.ReadUInt16LittleEndian(s13[0..2]));
            ushort mLen = BinaryPrimitives.ReadUInt16LittleEndian(s13[2..4]);
            Assert.AreEqual("HVRDP-HOST\0", Encoding.ASCII.GetString(s13.Slice(4, mLen)));

            // Textbook RSA decrypt: m = c^d mod n (unsigned little-endian)
            BigInteger n = new(priv.Modulus, isUnsigned: true, isBigEndian: true);
            BigInteger d = new(priv.D!, isUnsigned: true, isBigEndian: true);
            BigInteger c = new(encPreMaster, isUnsigned: true, isBigEndian: false);
            BigInteger m = BigInteger.ModPow(c, d, n);
            byte[] serverRecoveredPreMaster = new byte[48];
            Assert.IsTrue(m.TryWriteBytes(serverRecoveredPreMaster, out _, isUnsigned: true, isBigEndian: false));

            byte[] srvMacSalt = new byte[16];
            byte[] srvLicKey = new byte[16];
            byte[] expectedHwid = new byte[20];
            RdpClientLicensing.DeriveLicensingKeysAndHwid(serverRecoveredPreMaster, clientRandom, serverRandom, "HVRDP-HOST", srvMacSalt, srvLicKey, expectedHwid);
            CollectionAssert.AreEqual(srvMacSalt, clientLic.MacSaltKey.ToArray());
            CollectionAssert.AreEqual(srvLicKey, clientLic.LicensingEncryptionKey.ToArray());
            CollectionAssert.AreEqual(expectedHwid, clientLic.HardwareId.ToArray());

            // Step 2: Server -> Client PLATFORM_CHALLENGE (0x02) -> Client emits CLIENT_PLATFORM_CHALLENGE_RESPONSE (0x15)
            byte[] clearChallenge = Encoding.ASCII.GetBytes("TEST_CHALLENGE\0\0");
            byte[] challengePdu = BuildServerPlatformChallengePdu(clearChallenge, srvMacSalt, srvLicKey);

            // Verify tampered MAC on PLATFORM_CHALLENGE is rejected before accepting valid packet
            byte[] tamperedChallenge = challengePdu.ToArray();
            tamperedChallenge[^1] ^= 0xFF;
            Assert.IsFalse(clientLic.TryProcessServerPacket(tamperedChallenge, out _, out _));

            Assert.IsTrue(clientLic.TryProcessServerPacket(challengePdu, out byte[]? chalRsp, out bool done2));
            Assert.IsFalse(done2);
            Assert.IsNotNull(chalRsp);
            Assert.AreEqual(RdpClientLicensing.MsgPlatformChallengeResponse, chalRsp[0]);

            // Mock server decrypts and verifies CLIENT_PLATFORM_CHALLENGE_RESPONSE (0x15)
            ReadOnlySpan<byte> s15 = chalRsp.AsSpan(4);
            Assert.AreEqual(RdpClientLicensing.BbEncryptedDataBlob, BinaryPrimitives.ReadUInt16LittleEndian(s15[0..2]));
            ushort encRespLen = BinaryPrimitives.ReadUInt16LittleEndian(s15[2..4]);
            byte[] decResp = RdpClientLicensing.TransformRc4WithLicenseKey(srvLicKey, s15.Slice(4, encRespLen));
            s15 = s15[(4 + encRespLen)..];

            Assert.AreEqual(RdpClientLicensing.BbEncryptedDataBlob, BinaryPrimitives.ReadUInt16LittleEndian(s15[0..2]));
            ushort encHwidLen = BinaryPrimitives.ReadUInt16LittleEndian(s15[2..4]);
            Assert.AreEqual((ushort)20, encHwidLen);
            byte[] decHwid = RdpClientLicensing.TransformRc4WithLicenseKey(srvLicKey, s15.Slice(4, encHwidLen));
            CollectionAssert.AreEqual(expectedHwid, decHwid);
            ReadOnlySpan<byte> clientRespMac = s15.Slice(4 + encHwidLen, 16);

            Assert.AreEqual(RdpClientLicensing.PlatformChallengeResponseVersion, BinaryPrimitives.ReadUInt16LittleEndian(decResp.AsSpan(0, 2)));
            Assert.AreEqual((ushort)clearChallenge.Length, BinaryPrimitives.ReadUInt16LittleEndian(decResp.AsSpan(6, 2)));
            CollectionAssert.AreEqual(clearChallenge, decResp[8..]);

            byte[] expectedRespMac = new byte[16];
            RdpClientLicensing.ComputeLicenseMac(srvMacSalt, [.. decResp, .. decHwid], expectedRespMac);
            CollectionAssert.AreEqual(expectedRespMac, clientRespMac.ToArray());

            // Step 3: Server -> Client NEW_LICENSE (0x03) or UPGRADE_LICENSE (0x04) -> IsCompleted == true
            byte[] newLicPdu = BuildServerNewOrUpgradeLicensePdu(finalMsgType, srvMacSalt, srvLicKey);
            byte[] tamperedLic = newLicPdu.ToArray();
            tamperedLic[^1] ^= 0x55;
            Assert.IsFalse(clientLic.TryProcessServerPacket(tamperedLic, out _, out _));

            Assert.IsTrue(clientLic.TryProcessServerPacket(newLicPdu, out byte[]? finalRsp, out bool done3));
            Assert.IsNull(finalRsp);
            Assert.IsTrue(done3);
            Assert.IsTrue(clientLic.IsCompleted);
        }

        // Verify ERROR_ALERT (0xFF) transitions: RESEND_LAST_MESSAGE, RESET_PHASE_TO_START, NO_TRANSITION (RDSH grace period), TOTAL_ABORT
        var transLic = new RdpClientLicensing(propCertBlob);
        byte[] req0 = BuildServerLicenseRequestPdu(new byte[32], []);
        Assert.IsTrue(transLic.TryProcessServerPacket(req0, out byte[]? sent13, out _));
        Assert.IsNotNull(sent13);

        // ST_RESEND_LAST_MESSAGE (0x04) -> re-emits sent13
        Assert.IsTrue(transLic.TryProcessServerPacket(BuildErrorAlertPdu(errorCode: 0x06, RdpClientLicensing.StResendLastMessage), out byte[]? resent, out bool resendDone));
        Assert.IsFalse(resendDone);
        CollectionAssert.AreEqual(sent13, resent);

        // ST_RESET_PHASE_TO_START (0x03) -> resets to Initial so another LICENSE_REQUEST succeeds
        Assert.IsTrue(transLic.TryProcessServerPacket(BuildErrorAlertPdu(errorCode: 0x06, RdpClientLicensing.StResetPhaseToStart), out byte[]? resetRsp, out bool resetDone));
        Assert.IsNull(resetRsp);
        Assert.IsFalse(resetDone);
        Assert.IsTrue(transLic.TryProcessServerPacket(req0, out byte[]? reIssued13, out _));
        Assert.IsNotNull(reIssued13);

        // ERR_NO_LICENSE_SERVER (0x06) + ST_NO_TRANSITION (0x02) (Windows Server RDSH grace-period grant) -> completes cleanly!
        Assert.IsTrue(transLic.TryProcessServerPacket(BuildErrorAlertPdu(errorCode: 0x06, RdpClientLicensing.StNoTransition), out byte[]? graceRsp, out bool graceDone));
        Assert.IsNull(graceRsp);
        Assert.IsTrue(graceDone);
        Assert.IsTrue(transLic.IsCompleted);

        // ST_TOTAL_ABORT (0x01) -> fails cleanly
        var abortLic = new RdpClientLicensing();
        Assert.IsFalse(abortLic.TryProcessServerPacket(BuildErrorAlertPdu(errorCode: 0x08, RdpClientLicensing.StTotalAbort), out _, out _));
    }

    [TestMethod]
    public async Task WaitForDemandActiveAsync_CompletesFullLicensingHandshake_OverTlsAndStandardRdpSecurityHigh()
    {
        const ushort userCh = 1007;
        const ushort ioCh = 1003;
        const uint shareId = 0x000103EAu;

        // 1. Live captured xrdp LICENSE_REQUEST (flagsHi = 0x013E) -> ERROR_ALERT(STATUS_VALID_CLIENT, flagsHi = 0x0010) -> DemandActive over TLS
        await using (var tlsSession = new HvRdpSession(new HvRdpSessionOptions
        {
            VmId = Guid.Parse("8e0db7f5-d5a1-4663-a1e3-a573f5a1233d"),
            EnhancedMode = true,
            Width = 1024,
            Height = 768,
        }))
        {
            using var s2c = new MemoryStream();
            s2c.Write(BuildMcsSendDataIndicationTpkt(userCh, ioCh, CapturedXrdp0924LicenseRequestIo));

            byte[] validClientAlert = BuildErrorAlertPdu(RdpClientLicensing.StatusValidClient, RdpClientLicensing.StNoTransition);
            byte[] alertWithFlagsHi = new byte[4 + validClientAlert.Length];
            BinaryPrimitives.WriteUInt16LittleEndian(alertWithFlagsHi.AsSpan(0, 2), RdpActivationAndPdu.SecLicensePkt);
            BinaryPrimitives.WriteUInt16LittleEndian(alertWithFlagsHi.AsSpan(2, 2), (ushort)validClientAlert.Length); // non-zero flagsHi!
            validClientAlert.CopyTo(alertWithFlagsHi.AsSpan(4));
            s2c.Write(BuildMcsSendDataIndicationTpkt(userCh, ioCh, alertWithFlagsHi));
            s2c.Write(BuildMcsSendDataIndicationTpkt(userCh, ioCh, BuildMinimalDemandActivePdu(shareId, 1024, 768)));
            s2c.Position = 0;

            using var c2s = new MemoryStream();
            await using var transport = new VmConnectTransport(s2c, c2s);
            DemandActiveInfo demand = await tlsSession.WaitForDemandActiveAsync(
                transport,
                new HvRdpSession.TransportReadBuffer(),
                new StaticChannelMux((_, _) => { }),
                new FastPathCodec(),
                new NullSink(),
                new RdpAutoDetect(),
                userCh,
                ioCh,
                messageChannelId: 0,
                securityLayer: null,
                CancellationToken.None);

            Assert.AreEqual(shareId, demand.ShareId);
            byte[] sentTpkt = c2s.ToArray();
            Assert.IsTrue(TpktFastPathFramer.TryUnwrapX224DataTpkt(sentTpkt, out ReadOnlySpan<byte> mcs));
            ReadOnlySpan<byte> per = mcs[6..];
            Assert.IsTrue(BerPerCodec.TryReadPerLength(ref per, out ushort payLen));
            ReadOnlySpan<byte> mcsPay = per[..payLen];
            Assert.AreEqual(RdpActivationAndPdu.SecLicensePkt, BinaryPrimitives.ReadUInt16LittleEndian(mcsPay[0..2]));
            Assert.AreEqual(RdpClientLicensing.MsgNewLicenseRequest, mcsPay[4]);
        }

        // 2. PROTOCOL_RDP (StandardRdpSecurity 128-bit High): unencrypted xrdp LICENSE_REQUEST (flagsHi=0x013E)
        //    -> client sends encrypted SEC_LICENSE_PKT | SEC_LICENSE_ENCRYPT_CS -> server sends encrypted ERROR_ALERT + encrypted DemandActive!
        await using (var rdpSession = new HvRdpSession(new HvRdpSessionOptions
        {
            VmId = Guid.Parse("8e0db7f5-d5a1-4663-a1e3-a573f5a1233d"),
            EnhancedMode = true,
            Width = 1024,
            Height = 768,
        }))
        {
            byte[] cRand = new byte[32];
            byte[] sRand = new byte[32];
            cRand.AsSpan().Fill(0x33);
            sRand.AsSpan().Fill(0x77);
            var serverSec = new StandardRdpSecurity(StandardRdpSecurity.EncryptionMethod128Bit, StandardRdpSecurity.EncryptionLevelHigh, cRand, sRand, isServerSide: true);
            var clientSec = new StandardRdpSecurity(StandardRdpSecurity.EncryptionMethod128Bit, StandardRdpSecurity.EncryptionLevelHigh, cRand, sRand, isServerSide: false);

            using var s2c = new MemoryStream();
            s2c.Write(BuildMcsSendDataIndicationTpkt(userCh, ioCh, CapturedXrdp0924LicenseRequestIo));
            byte[] encAlert = serverSec.WrapSlowPathPayload(
                RdpActivationAndPdu.SecLicensePkt,
                BuildErrorAlertPdu(RdpClientLicensing.StatusValidClient, RdpClientLicensing.StNoTransition));
            s2c.Write(BuildMcsSendDataIndicationTpkt(userCh, ioCh, encAlert));
            byte[] encDemand = serverSec.WrapSlowPathPayload(0, BuildMinimalDemandActivePdu(shareId, 1024, 768));
            s2c.Write(BuildMcsSendDataIndicationTpkt(userCh, ioCh, encDemand));
            s2c.Position = 0;

            using var c2s = new MemoryStream();
            await using var transport = new VmConnectTransport(s2c, c2s);
            DemandActiveInfo demand = await rdpSession.WaitForDemandActiveAsync(
                transport,
                new HvRdpSession.TransportReadBuffer(),
                new StaticChannelMux((_, _) => { }),
                new FastPathCodec(),
                new NullSink(),
                new RdpAutoDetect(),
                userCh,
                ioCh,
                messageChannelId: 0,
                clientSec,
                CancellationToken.None);

            Assert.AreEqual(shareId, demand.ShareId);
            byte[] sentTpkt = c2s.ToArray();
            Assert.IsTrue(TpktFastPathFramer.TryUnwrapX224DataTpkt(sentTpkt, out ReadOnlySpan<byte> mcs));
            ReadOnlySpan<byte> per = mcs[6..];
            Assert.IsTrue(BerPerCodec.TryReadPerLength(ref per, out ushort payLen));
            ReadOnlySpan<byte> unwrapped = per[..payLen];
            Assert.IsTrue(serverSec.TryUnwrapSlowPathPayload(ref unwrapped, expectSecurityHeader: true, out ushort outFlags));
            Assert.AreNotEqual(0, outFlags & RdpActivationAndPdu.SecLicensePkt);
            Assert.AreNotEqual(0, outFlags & RdpActivationAndPdu.SecLicenseEncryptCs);
            Assert.AreNotEqual(0, outFlags & RdpActivationAndPdu.SecEncrypt);
            Assert.AreEqual(RdpClientLicensing.MsgNewLicenseRequest, unwrapped[0]);

            // Also verify encrypted FastPath Output (e.g. Pointer Position update: code=0x08, size=4, x=320, y=240)
            // decrypts into the sink rather than reading stale ciphertext bytes!
            byte[] clearFpUpdate = [0x08, 0x04, 0x00, 0x40, 0x01, 0xF0, 0x00];
            byte[] encFpPdu = serverSec.WrapFastPathInput(numEvents: 1, clearFpUpdate);
            var ptrSink = new RecordingPointerSink();
            var fpCodec = new FastPathCodec();
            Assert.IsTrue(TpktFastPathFramer.TryInspectFrame(encFpPdu, out FramedPduHeader fpHdr, out _, out _));
            fpCodec.ProcessFastPathOutputFrame(encFpPdu, fpHdr.HeaderLength, clientSec, ptrSink);
            Assert.AreEqual((320, 240), ptrSink.LastPosition);
        }
    }

    [TestMethod]
    public void RdpgfxChannel_BalancedAndFrameRateAdvertiseHevcOnV112Plus_WhileQualityDisablesHevc()
    {
        using var compositor = new FrameCompositor();
        using var hwPipeline = new GfxSurfacePipeline(compositor, () => { }, _ => { });

        // 1. Quality mode: never advertises HevcEnable even if host supports HEVC
        var qualityGfx = new RdpgfxChannel(hwPipeline, HvRdpQualityMode.Quality, (_, _) => { });
        _ = qualityGfx.BuildCapsAdvertisePdu(out List<RdpgfxChannel.AdvertisedCapSet> qCaps);
        foreach (RdpgfxChannel.AdvertisedCapSet cap in qCaps)
            Assert.AreEqual(0u, cap.Flags & RdpgfxCapsFlags.HevcEnable, $"Quality mode must omit HevcEnable on 0x{cap.Version:X8}.");

        // 2. ForceDisableHevc: omits HevcEnable in Balanced & FrameRate
        using var noHevcPipeline = new GfxSurfacePipeline(compositor, () => { }, _ => { }, forceDisableHevc: true);
        Assert.IsFalse(noHevcPipeline.CanDecodeHevc);
        var noHevcBalanced = new RdpgfxChannel(noHevcPipeline, HvRdpQualityMode.Balanced, (_, _) => { });
        _ = noHevcBalanced.BuildCapsAdvertisePdu(out List<RdpgfxChannel.AdvertisedCapSet> noHevcCaps);
        foreach (RdpgfxChannel.AdvertisedCapSet cap in noHevcCaps)
            Assert.AreEqual(0u, cap.Flags & RdpgfxCapsFlags.HevcEnable);

        // 3. When host GPU MFT supports HEVC, BOTH Balanced and FrameRate must advertise HevcEnable on V112, V113, V115,
        //    and Balanced must retain AvcMmEnable on V113 & V115!
        if (hwPipeline.CanDecodeHevc)
        {
            var balancedGfx = new RdpgfxChannel(hwPipeline, HvRdpQualityMode.Balanced, (_, _) => { });
            _ = balancedGfx.BuildCapsAdvertisePdu(out List<RdpgfxChannel.AdvertisedCapSet> balCaps);

            Assert.AreEqual(0u, balCaps.Find(c => c.Version == RdpgfxCapVersions.V111).Flags & RdpgfxCapsFlags.HevcEnable);
            Assert.AreNotEqual(0u, balCaps.Find(c => c.Version == RdpgfxCapVersions.V112).Flags & RdpgfxCapsFlags.HevcEnable);
            Assert.AreNotEqual(0u, balCaps.Find(c => c.Version == RdpgfxCapVersions.V113).Flags & RdpgfxCapsFlags.HevcEnable);
            Assert.AreNotEqual(0u, balCaps.Find(c => c.Version == RdpgfxCapVersions.V115).Flags & RdpgfxCapsFlags.HevcEnable);

            if (hwPipeline.CanDecodeH264)
            {
                Assert.AreNotEqual(0u, balCaps.Find(c => c.Version == RdpgfxCapVersions.V113).Flags & RdpgfxCapsFlags.AvcMmEnable);
                Assert.AreNotEqual(0u, balCaps.Find(c => c.Version == RdpgfxCapVersions.V115).Flags & RdpgfxCapsFlags.AvcMmEnable);
            }

            var frameRateGfx = new RdpgfxChannel(hwPipeline, HvRdpQualityMode.FrameRate, (_, _) => { });
            _ = frameRateGfx.BuildCapsAdvertisePdu(out List<RdpgfxChannel.AdvertisedCapSet> frCaps);
            Assert.AreNotEqual(0u, frCaps.Find(c => c.Version == RdpgfxCapVersions.V112).Flags & RdpgfxCapsFlags.HevcEnable);
            Assert.AreNotEqual(0u, frCaps.Find(c => c.Version == RdpgfxCapVersions.V115).Flags & RdpgfxCapsFlags.HevcEnable);
        }
    }

    private sealed class NullSink : IFastPathUpdateSink
    {
        public void OnPointerHidden() { }
        public void OnPointerDefault() { }
        public void OnPointerPosition(int x, int y) { }
        public void OnPointerShape(DecodedPointerImage image) { }
        public void OnSurfaceFrameMarker(bool isBegin, uint frameId) { }
        public void OnSurfaceBits(in SurfaceBitsCommand command) { }
        public void OnLegacyBitmapUpdate(ReadOnlySpan<LegacyBitmapRectUpdate> rectangles) { }
    }

    private sealed class RecordingPointerSink : IFastPathUpdateSink
    {
        public (int X, int Y) LastPosition { get; private set; }
        public void OnPointerHidden() { }
        public void OnPointerDefault() { }
        public void OnPointerPosition(int x, int y) => LastPosition = (x, y);
        public void OnPointerShape(DecodedPointerImage image) { }
        public void OnSurfaceFrameMarker(bool isBegin, uint frameId) { }
        public void OnSurfaceBits(in SurfaceBitsCommand command) { }
        public void OnLegacyBitmapUpdate(ReadOnlySpan<LegacyBitmapRectUpdate> rectangles) { }
    }

    private static byte[] BuildProprietaryRsa1ServerCertBlob(RSAParameters rsaParams)
    {
        int modLen = rsaParams.Modulus!.Length;
        byte[] modLe = rsaParams.Modulus.ToArray();
        Array.Reverse(modLe);

        byte[] expLe = new byte[4];
        byte[] expBe = rsaParams.Exponent!;
        for (int i = 0; i < expBe.Length && i < 4; i++)
            expLe[i] = expBe[expBe.Length - 1 - i];

        int rsaKeyBlobLen = 20 + modLen + 8;
        int totalLen = 16 + rsaKeyBlobLen + 4 + 64;
        byte[] blob = new byte[totalLen];
        BinaryPrimitives.WriteUInt32LittleEndian(blob.AsSpan(0, 4), 1u); // CERT_CHAIN_VERSION_1
        BinaryPrimitives.WriteUInt32LittleEndian(blob.AsSpan(4, 4), 1u); // SIGNATURE_ALG_RSA
        BinaryPrimitives.WriteUInt32LittleEndian(blob.AsSpan(8, 4), 1u); // KEY_EXCHANGE_ALG_RSA
        BinaryPrimitives.WriteUInt16LittleEndian(blob.AsSpan(12, 2), 0x0006); // BB_RSA_KEY_BLOB
        BinaryPrimitives.WriteUInt16LittleEndian(blob.AsSpan(14, 2), (ushort)rsaKeyBlobLen);

        "RSA1"u8.CopyTo(blob.AsSpan(16, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(blob.AsSpan(20, 4), (uint)(modLen + 8));
        BinaryPrimitives.WriteUInt32LittleEndian(blob.AsSpan(24, 4), (uint)(modLen * 8));
        BinaryPrimitives.WriteUInt32LittleEndian(blob.AsSpan(28, 4), (uint)(modLen - 1));
        expLe.CopyTo(blob.AsSpan(32, 4));
        modLe.CopyTo(blob.AsSpan(36, modLen));

        int sigOff = 16 + rsaKeyBlobLen;
        BinaryPrimitives.WriteUInt16LittleEndian(blob.AsSpan(sigOff, 2), 0x0008);
        BinaryPrimitives.WriteUInt16LittleEndian(blob.AsSpan(sigOff + 2, 2), 64);
        return blob;
    }

    private static byte[] BuildX509ChainVersion2ServerCertBlob(RSA rsa)
    {
        var req = new CertificateRequest("CN=HvRDP-RDSH-Test", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using X509Certificate2 cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
        byte[] der = cert.RawData;

        byte[] blob = new byte[4 + 4 + 4 + der.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(blob.AsSpan(0, 4), 2u); // CERT_CHAIN_VERSION_2
        BinaryPrimitives.WriteUInt32LittleEndian(blob.AsSpan(4, 4), 1u); // NumCertBlobs = 1
        BinaryPrimitives.WriteUInt32LittleEndian(blob.AsSpan(8, 4), (uint)der.Length);
        der.CopyTo(blob.AsSpan(12));
        return blob;
    }

    private static byte[] BuildServerLicenseRequestPdu(ReadOnlySpan<byte> serverRandom32, ReadOnlySpan<byte> serverCertBlob)
    {
        byte[] company = Encoding.Unicode.GetBytes("Microsoft Corporation\0");
        byte[] prodId = Encoding.Unicode.GetBytes("A02\0");
        byte[] scope = "microsoft.com\0"u8.ToArray();

        var w = new ArrayBufferWriter<byte>(512);
        Span<byte> pre = w.GetSpan(4);
        pre.Clear();
        w.Advance(4);

        serverRandom32.CopyTo(w.GetSpan(32));
        w.Advance(32);

        Span<byte> piHdr = w.GetSpan(8);
        BinaryPrimitives.WriteUInt32LittleEndian(piHdr[0..4], 0x00040000u);
        BinaryPrimitives.WriteUInt32LittleEndian(piHdr[4..8], (uint)company.Length);
        w.Advance(8);
        company.CopyTo(w.GetSpan(company.Length));
        w.Advance(company.Length);

        BinaryPrimitives.WriteUInt32LittleEndian(w.GetSpan(4), (uint)prodId.Length);
        w.Advance(4);
        prodId.CopyTo(w.GetSpan(prodId.Length));
        w.Advance(prodId.Length);

        // KeyExchangeList (KEY_EXCHANGE_ALG_RSA = 1)
        Span<byte> ke = w.GetSpan(8);
        BinaryPrimitives.WriteUInt16LittleEndian(ke[0..2], RdpClientLicensing.BbKeyExchgAlgBlob);
        BinaryPrimitives.WriteUInt16LittleEndian(ke[2..4], 4);
        BinaryPrimitives.WriteUInt32LittleEndian(ke[4..8], RdpClientLicensing.KeyExchangeAlgRsa);
        w.Advance(8);

        // ServerCertificate blob
        Span<byte> cb = w.GetSpan(4 + serverCertBlob.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(cb[0..2], RdpClientLicensing.BbCertificateBlob);
        BinaryPrimitives.WriteUInt16LittleEndian(cb[2..4], (ushort)serverCertBlob.Length);
        serverCertBlob.CopyTo(cb[4..]);
        w.Advance(4 + serverCertBlob.Length);

        // ScopeList (1 scope)
        Span<byte> sc = w.GetSpan(8 + scope.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(sc[0..4], 1u);
        BinaryPrimitives.WriteUInt16LittleEndian(sc[4..6], RdpClientLicensing.BbScopeBlob);
        BinaryPrimitives.WriteUInt16LittleEndian(sc[6..8], (ushort)scope.Length);
        scope.CopyTo(sc[8..]);
        w.Advance(8 + scope.Length);

        byte[] pdu = w.WrittenSpan.ToArray();
        pdu[0] = RdpClientLicensing.MsgLicenseRequest;
        pdu[1] = RdpClientLicensing.PreambleVersion30;
        BinaryPrimitives.WriteUInt16LittleEndian(pdu.AsSpan(2, 2), (ushort)pdu.Length);
        return pdu;
    }

    private static byte[] BuildServerPlatformChallengePdu(ReadOnlySpan<byte> clearChallenge, ReadOnlySpan<byte> macSaltKey16, ReadOnlySpan<byte> licEncKey16)
    {
        byte[] enc = RdpClientLicensing.TransformRc4WithLicenseKey(licEncKey16, clearChallenge);
        byte[] mac = new byte[16];
        RdpClientLicensing.ComputeLicenseMac(macSaltKey16, clearChallenge, mac);

        byte[] pdu = new byte[4 + 4 + (4 + enc.Length) + 16];
        pdu[0] = RdpClientLicensing.MsgPlatformChallenge;
        pdu[1] = RdpClientLicensing.PreambleVersion30;
        BinaryPrimitives.WriteUInt16LittleEndian(pdu.AsSpan(2, 2), (ushort)pdu.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(pdu.AsSpan(8, 2), RdpClientLicensing.BbEncryptedDataBlob);
        BinaryPrimitives.WriteUInt16LittleEndian(pdu.AsSpan(10, 2), (ushort)enc.Length);
        enc.CopyTo(pdu.AsSpan(12));
        mac.CopyTo(pdu.AsSpan(12 + enc.Length));
        return pdu;
    }

    private static byte[] BuildServerNewOrUpgradeLicensePdu(byte msgType, ReadOnlySpan<byte> macSaltKey16, ReadOnlySpan<byte> licEncKey16)
    {
        byte[] scope = "microsoft.com\0"u8.ToArray();
        byte[] comp = Encoding.Unicode.GetBytes("Microsoft\0");
        byte[] prod = Encoding.Unicode.GetBytes("A02\0");
        byte[] cal = [1, 2, 3, 4, 5, 6, 7, 8];

        var info = new ArrayBufferWriter<byte>(128);
        BinaryPrimitives.WriteUInt32LittleEndian(info.GetSpan(4), 0x00060000u);
        info.Advance(4);
        WriteCounted(info, scope);
        WriteCounted(info, comp);
        WriteCounted(info, prod);
        WriteCounted(info, cal);

        byte[] clearInfo = info.WrittenSpan.ToArray();
        byte[] encInfo = RdpClientLicensing.TransformRc4WithLicenseKey(licEncKey16, clearInfo);
        byte[] mac = new byte[16];
        RdpClientLicensing.ComputeLicenseMac(macSaltKey16, clearInfo, mac);

        byte[] pdu = new byte[4 + (4 + encInfo.Length) + 16];
        pdu[0] = msgType;
        pdu[1] = RdpClientLicensing.PreambleVersion30;
        BinaryPrimitives.WriteUInt16LittleEndian(pdu.AsSpan(2, 2), (ushort)pdu.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(pdu.AsSpan(4, 2), RdpClientLicensing.BbEncryptedDataBlob);
        BinaryPrimitives.WriteUInt16LittleEndian(pdu.AsSpan(6, 2), (ushort)encInfo.Length);
        encInfo.CopyTo(pdu.AsSpan(8));
        mac.CopyTo(pdu.AsSpan(8 + encInfo.Length));
        return pdu;

        static void WriteCounted(IBufferWriter<byte> w, ReadOnlySpan<byte> data)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(w.GetSpan(4), (uint)data.Length);
            w.Advance(4);
            data.CopyTo(w.GetSpan(data.Length));
            w.Advance(data.Length);
        }
    }

    private static byte[] BuildErrorAlertPdu(uint errorCode, uint stateTransition)
    {
        byte[] pdu = new byte[16];
        pdu[0] = RdpClientLicensing.MsgErrorAlert;
        pdu[1] = RdpClientLicensing.PreambleVersion30;
        BinaryPrimitives.WriteUInt16LittleEndian(pdu.AsSpan(2, 2), 16);
        BinaryPrimitives.WriteUInt32LittleEndian(pdu.AsSpan(4, 4), errorCode);
        BinaryPrimitives.WriteUInt32LittleEndian(pdu.AsSpan(8, 4), stateTransition);
        BinaryPrimitives.WriteUInt16LittleEndian(pdu.AsSpan(12, 2), RdpClientLicensing.BbErrorBlob);
        BinaryPrimitives.WriteUInt16LittleEndian(pdu.AsSpan(14, 2), 0);
        return pdu;
    }

    private static byte[] BuildMcsSendDataIndicationTpkt(ushort userId, ushort channelId, ReadOnlySpan<byte> payload)
    {
        byte[] tpkt = McsSession.BuildSendDataRequestTpkt(userId, channelId, payload);
        tpkt[7] = (byte)((byte)McsDomainPduType.SendDataIndication << 2);
        return tpkt;
    }

    private static byte[] BuildMinimalDemandActivePdu(uint shareId, ushort width, ushort height)
    {
        ReadOnlySpan<byte> src = "RDP\0"u8;
        byte[] caps = new byte[4 + 24 + 28 + 88];
        BinaryPrimitives.WriteUInt16LittleEndian(caps.AsSpan(0, 2), 3);
        BinaryPrimitives.WriteUInt16LittleEndian(caps.AsSpan(4, 2), 0x0001);
        BinaryPrimitives.WriteUInt16LittleEndian(caps.AsSpan(6, 2), 24);
        BinaryPrimitives.WriteUInt16LittleEndian(caps.AsSpan(28, 2), 0x0002);
        BinaryPrimitives.WriteUInt16LittleEndian(caps.AsSpan(30, 2), 28);
        BinaryPrimitives.WriteUInt16LittleEndian(caps.AsSpan(32, 2), 32);
        BinaryPrimitives.WriteUInt16LittleEndian(caps.AsSpan(40, 2), width);
        BinaryPrimitives.WriteUInt16LittleEndian(caps.AsSpan(42, 2), height);
        BinaryPrimitives.WriteUInt16LittleEndian(caps.AsSpan(56, 2), 0x000D);
        BinaryPrimitives.WriteUInt16LittleEndian(caps.AsSpan(58, 2), 88);
        BinaryPrimitives.WriteUInt16LittleEndian(caps.AsSpan(60, 2), 0x00B9);

        int totalLen = 6 + 8 + src.Length + caps.Length + 4;
        byte[] pdu = new byte[totalLen];
        BinaryPrimitives.WriteUInt16LittleEndian(pdu.AsSpan(0, 2), (ushort)totalLen);
        BinaryPrimitives.WriteUInt16LittleEndian(pdu.AsSpan(2, 2), 0x0011);
        BinaryPrimitives.WriteUInt16LittleEndian(pdu.AsSpan(4, 2), 0x03EA);
        BinaryPrimitives.WriteUInt32LittleEndian(pdu.AsSpan(6, 4), shareId);
        BinaryPrimitives.WriteUInt16LittleEndian(pdu.AsSpan(10, 2), (ushort)src.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(pdu.AsSpan(12, 2), (ushort)caps.Length);
        src.CopyTo(pdu.AsSpan(14));
        caps.CopyTo(pdu.AsSpan(14 + src.Length));
        return pdu;
    }
}

using System.Buffers;
using System.Buffers.Binary;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using HvRDP.Channels;
using HvRDP.Protocol;
using HvRDP.Security;
using HvRDP.Transport;

namespace HvRDP.Tests;

public sealed partial class LinuxXrdpAndLicensingTests
{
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
        // -> client sends encrypted SEC_LICENSE_PKT | SEC_LICENSE_ENCRYPT_CS -> server sends encrypted ERROR_ALERT + encrypted DemandActive!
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
}

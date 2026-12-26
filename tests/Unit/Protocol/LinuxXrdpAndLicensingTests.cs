using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using HvRDP.Channels;
using HvRDP.Graphics;
using HvRDP.Memory;
using HvRDP.Protocol;
using HvRDP.Security;

namespace HvRDP.Tests;

/// <summary>
/// Unit verification for:
/// <list type="number">
/// <item><c>TS_SECURITY_HEADER.flagsHi</c> non-zero tolerance against real <c>xrdp 0.9.24</c> wire headers.</item>
/// <item>Full client licensing state machine (<c>0x01 → 0x13 → 0x02 → 0x15 → 0x03/0x04/0xFF</c>) across Proprietary <c>RSA1</c>, X.509, and <c>SC_SECURITY</c> fallback certificates.</item>
/// <item><c>RDPGFX V112+</c> <c>HevcEnable</c> capability advertisement in <see cref="HvRdpQualityMode.Balanced"/> and <see cref="HvRdpQualityMode.FrameRate"/>.</item>
/// </list>
/// </summary>
[TestClass]
public sealed partial class LinuxXrdpAndLicensingTests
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
        // and Balanced must retain AvcMmEnable on V113 & V115!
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

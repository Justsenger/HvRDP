using System.Buffers.Binary;

namespace HvRDP.Protocol;

internal static partial class RdpActivationAndPdu
{
    public static bool TryParseSlowPathIoPayloads(
        ReadOnlyMemory<byte> mcsPayload,
        bool expectBasicSecurityHeader,
        IRdpSecurityLayer? securityLayer,
        out bool isLicensingValid,
        List<ParsedSlowPathPdu> results)
    {
        isLicensingValid = false;
        results.Clear();

        ReadOnlySpan<byte> s = mcsPayload.Span;
        int baseOffset = 0;

        if (securityLayer is { IsEncrypted: true })
        {
            byte[] copy = s.ToArray();
            ReadOnlySpan<byte> unwrapped = copy;
            if (!securityLayer.TryUnwrapSlowPathPayload(ref unwrapped, expectSecurityHeader: expectBasicSecurityHeader, out ushort secFlags))
                return false;

            if ((secFlags & (SecLicensePkt | SecLicenseEncryptCs)) != 0)
            {
                isLicensingValid = RdpClientLicensing.IsValidServerLicensingPreamble(unwrapped);
                if (isLicensingValid)
                    results.Add(new ParsedSlowPathPdu(SlowPathDataPduKind.Licensing, default, 0, 0, unwrapped.ToArray()));
                return isLicensingValid;
            }

            if ((secFlags & SecAutodetectReq) != 0)
            {
                results.Add(new ParsedSlowPathPdu(SlowPathDataPduKind.AutoDetectRequest, default, 0, 0, unwrapped.ToArray()));
                return true;
            }

            if ((secFlags & SecAutodetectRsp) != 0)
            {
                results.Add(new ParsedSlowPathPdu(SlowPathDataPduKind.AutoDetectResponse, default, 0, 0, unwrapped.ToArray()));
                return true;
            }

            if ((secFlags & SecHeartbeat) != 0)
                return true;

            mcsPayload = unwrapped.ToArray();
            s = mcsPayload.Span;
            baseOffset = 0;
        }
        else if (expectBasicSecurityHeader && s.Length >= 4)
        {
            // TS_SECURITY_HEADER.flagsHi (bytes 2..4) is unused and MUST be
            // ignored on receipt (e.g. Linux xrdp populates flagsHi with the licensing PDU byte length).
            ushort secFlags = BinaryPrimitives.ReadUInt16LittleEndian(s[0..2]);
            if ((secFlags & (SecLicensePkt | SecLicenseEncryptCs)) != 0 &&
                (secFlags & ~(SecLicensePkt | SecLicenseEncryptCs)) == 0 &&
                RdpClientLicensing.IsValidServerLicensingPreamble(s[4..]))
            {
                isLicensingValid = true;
                results.Add(new ParsedSlowPathPdu(SlowPathDataPduKind.Licensing, default, 0, 0, mcsPayload[4..]));
                return true;
            }

            ushort secondWord = BinaryPrimitives.ReadUInt16LittleEndian(s[2..4]);
            bool looksLikeShareControl = s.Length == secFlags && (secondWord & 0xFFF0) == TsProtocolVersion;
            if (!looksLikeShareControl &&
                (secFlags & (SecAutodetectReq | SecAutodetectRsp | SecHeartbeat)) != 0 &&
                (secFlags & ~(SecAutodetectReq | SecAutodetectRsp | SecHeartbeat)) == 0)
            {
                if ((secFlags & SecAutodetectReq) != 0)
                    results.Add(new ParsedSlowPathPdu(SlowPathDataPduKind.AutoDetectRequest, default, 0, 0, mcsPayload[4..]));
                else if ((secFlags & SecAutodetectRsp) != 0)
                    results.Add(new ParsedSlowPathPdu(SlowPathDataPduKind.AutoDetectResponse, default, 0, 0, mcsPayload[4..]));
                return true;
            }
        }

        if (s.Length < 4)
            return false;

        while (s.Length > 3)
        {
            ushort totalLength = BinaryPrimitives.ReadUInt16LittleEndian(s[0..2]);

            // T.128 Flow Control PDU (totalLength == 0x8000, 8 bytes total) — ignore for Windows Server compatibility
            if (totalLength == 0x8000)
            {
                if (s.Length < 8)
                    return false;
                s = s[8..];
                baseOffset += 8;
                continue;
            }

            if (totalLength < 4 || totalLength > s.Length)
                return false;

            ushort pduTypeField = BinaryPrimitives.ReadUInt16LittleEndian(s[2..4]);
            int ctrlHeaderLen = totalLength > 5 ? 6 : 4;
            if (totalLength < ctrlHeaderLen)
                return false;

            ushort pduType = (ushort)(pduTypeField & 0x000F);
            switch (pduType)
            {
                case PduTypeDemandActive:
                    if (!TryParseDemandActiveBody(s.Slice(ctrlHeaderLen, totalLength - ctrlHeaderLen), out var demand))
                        return false;
                    results.Add(new ParsedSlowPathPdu(SlowPathDataPduKind.DemandActive, demand, 0, 0, ReadOnlyMemory<byte>.Empty));
                    break;

                case PduTypeDeactivateAll:
                    results.Add(new ParsedSlowPathPdu(SlowPathDataPduKind.DeactivateAll, default, 0, 0, ReadOnlyMemory<byte>.Empty));
                    break;

                case PduTypeData:
                {
                    if (totalLength < 18)
                        return false;

                    // Share Data Header: shareId(4), pad1(1), streamId(1), uncompressedLen(2), pduType2(1), compressedType(1), compressedLen(2)
                    byte pduType2 = s[14];
                    byte compressedType = s[15];
                    if ((compressedType & 0x20) != 0)
                    {
                        // Bulk MPPC compression is explicitly disabled in our General Capability Set; reject unexpected compressed ShareData.
                        return false;
                    }

                    ReadOnlySpan<byte> dataBody = s.Slice(18, totalLength - 18);
                    int dataBodyOffset = baseOffset + 18;

                    switch (pduType2)
                    {
                        case PduType2Synchronize:
                            results.Add(new ParsedSlowPathPdu(SlowPathDataPduKind.Synchronize, default, 0, 0, ReadOnlyMemory<byte>.Empty));
                            break;

                        case PduType2Control:
                            results.Add(new ParsedSlowPathPdu(SlowPathDataPduKind.Control, default, 0, 0, ReadOnlyMemory<byte>.Empty));
                            break;

                        case PduType2FontMap:
                            results.Add(new ParsedSlowPathPdu(SlowPathDataPduKind.FontMap, default, 0, 0, ReadOnlyMemory<byte>.Empty));
                            break;

                        case PduType2SetErrorInfo:
                            if (dataBody.Length < 4)
                                return false;
                            uint errInfo = BinaryPrimitives.ReadUInt32LittleEndian(dataBody[0..4]);
                            results.Add(new ParsedSlowPathPdu(SlowPathDataPduKind.SetErrorInfo, default, errInfo, 0, ReadOnlyMemory<byte>.Empty));
                            break;

                        case PduType2SaveSessionInfo:
                            if (dataBody.Length < 4)
                                return false;
                            uint infoType = BinaryPrimitives.ReadUInt32LittleEndian(dataBody[0..4]);
                            results.Add(new ParsedSlowPathPdu(SlowPathDataPduKind.SaveSessionInfo, default, 0, infoType, ReadOnlyMemory<byte>.Empty));
                            break;

                        case PduType2Update:
                            results.Add(new ParsedSlowPathPdu(
                                SlowPathDataPduKind.Update,
                                default,
                                0,
                                0,
                                mcsPayload.Slice(dataBodyOffset, totalLength - 18)));
                            break;

                        case PduType2AutodetectRequest:
                            results.Add(new ParsedSlowPathPdu(
                                SlowPathDataPduKind.AutoDetectRequest,
                                default,
                                0,
                                0,
                                mcsPayload.Slice(dataBodyOffset, totalLength - 18)));
                            break;

                        case PduType2AutodetectResponse:
                            results.Add(new ParsedSlowPathPdu(
                                SlowPathDataPduKind.AutoDetectResponse,
                                default,
                                0,
                                0,
                                mcsPayload.Slice(dataBodyOffset, totalLength - 18)));
                            break;

                        default:
                            results.Add(new ParsedSlowPathPdu(SlowPathDataPduKind.None, default, 0, 0, ReadOnlyMemory<byte>.Empty));
                            break;
                    }
                    break;
                }

                default:
                    results.Add(new ParsedSlowPathPdu(SlowPathDataPduKind.None, default, 0, 0, ReadOnlyMemory<byte>.Empty));
                    break;
            }

            s = s[totalLength..];
            baseOffset += totalLength;
        }

        return true;
    }

    public static bool TryParseSlowPathIoPayload(
        ReadOnlyMemory<byte> mcsPayload,
        bool expectBasicSecurityHeader,
        IRdpSecurityLayer? securityLayer,
        out bool isLicensingValid,
        out ParsedSlowPathPdu parsed)
    {
        var list = new List<ParsedSlowPathPdu>(2);
        if (!TryParseSlowPathIoPayloads(mcsPayload, expectBasicSecurityHeader, securityLayer, out isLicensingValid, list))
        {
            parsed = default;
            return false;
        }

        parsed = list.Count > 0 ? list[0] : default;
        return true;
    }

    private static bool TryParseDemandActiveBody(ReadOnlySpan<byte> body, out DemandActiveInfo info)
    {
        info = default;
        if (body.Length < 8)
            return false;

        uint shareId = BinaryPrimitives.ReadUInt32LittleEndian(body[0..4]);
        ushort lenSource = BinaryPrimitives.ReadUInt16LittleEndian(body[4..6]);
        ushort lenCaps = BinaryPrimitives.ReadUInt16LittleEndian(body[6..8]);

        // Note: Demand Active ends with a trailing 4-byte sessionId after combinedCapabilities.
        if (8L + lenSource + 4L > body.Length)
            return false;

        ReadOnlySpan<byte> capsArea = body[(8 + lenSource)..];
        if (capsArea.Length < 4)
            return false;

        ushort numCaps = BinaryPrimitives.ReadUInt16LittleEndian(capsArea[0..2]);
        ReadOnlySpan<byte> cursor = capsArea[4..];
        if (lenCaps >= 4 && lenCaps - 4 <= cursor.Length)
            cursor = cursor[..(lenCaps - 4)];

        int desktopW = 0;
        int desktopH = 0;
        bool supportsUnicode = false;
        bool supportsRelMouse = false;
        bool supportsFastPathIn = false;
        bool supportsRefreshRect = false;
        bool supportsSuppressOut = false;
        ushort colorPtrCache = 20;
        ushort newPtrCache = 0;
        ushort serverInputFlags = 0x0001;
        ulong serverCapMask = 0;
        ushort serverLargePtrFlags = 0;
        uint serverMultifragMax = 0;

        for (int i = 0; i < numCaps && !cursor.IsEmpty; i++)
        {
            if (cursor.Length < 4)
                return false;

            ushort capType = BinaryPrimitives.ReadUInt16LittleEndian(cursor[0..2]);
            ushort capLen = BinaryPrimitives.ReadUInt16LittleEndian(cursor[2..4]);
            if (capLen < 4 || capLen > cursor.Length)
                return false;

            if (capType < 64)
                serverCapMask |= 1UL << capType;

            ReadOnlySpan<byte> capData = cursor.Slice(4, capLen - 4);
            cursor = cursor[capLen..];

            switch (capType)
            {
                case CapTypeGeneral:
                    if (capData.Length >= 18)
                    {
                        supportsRefreshRect = capData[16] != 0;
                        supportsSuppressOut = capData[17] != 0;
                    }
                    break;

                case CapTypeBitmap:
                    if (capData.Length >= 12)
                    {
                        desktopW = BinaryPrimitives.ReadUInt16LittleEndian(capData[8..10]);
                        desktopH = BinaryPrimitives.ReadUInt16LittleEndian(capData[10..12]);
                    }
                    break;

                case CapTypePointer:
                    if (capData.Length >= 4)
                        colorPtrCache = BinaryPrimitives.ReadUInt16LittleEndian(capData[2..4]);
                    if (capData.Length >= 6)
                        newPtrCache = BinaryPrimitives.ReadUInt16LittleEndian(capData[4..6]);
                    break;

                case CapTypeInput:
                    if (capData.Length >= 2)
                    {
                        ushort inFlags = BinaryPrimitives.ReadUInt16LittleEndian(capData[0..2]);
                        serverInputFlags = inFlags;
                        supportsFastPathIn = (inFlags & (0x0008 | 0x0020)) != 0;
                        supportsUnicode = (inFlags & 0x0010) != 0;
                        supportsRelMouse = (inFlags & 0x0080) != 0;
                    }
                    break;

                case CapTypeLargePointer:
                    if (capData.Length >= 2)
                        serverLargePtrFlags = BinaryPrimitives.ReadUInt16LittleEndian(capData[0..2]);
                    break;

                case CapTypeMultiFragmentUpdate:
                    if (capData.Length >= 4)
                        serverMultifragMax = BinaryPrimitives.ReadUInt32LittleEndian(capData[0..4]);
                    break;
            }
        }

        if (desktopW > HvRdpLimits.MaxSurfaceDimension || desktopH > HvRdpLimits.MaxSurfaceDimension)
            return false;

        info = new DemandActiveInfo(
            shareId,
            desktopW,
            desktopH,
            supportsUnicode,
            supportsRelMouse,
            supportsFastPathIn,
            supportsRefreshRect,
            supportsSuppressOut,
            colorPtrCache,
            newPtrCache,
            serverInputFlags,
            serverCapMask,
            serverLargePtrFlags,
            serverMultifragMax);
        return true;
    }
}

using System.Buffers.Binary;

namespace HvRDP.Protocol;

/// <summary>
/// Sans-I/O RDP8 Network Characteristics Auto-Detection state machine (<c>MS-RDPBCGR §2.2.14</c>).
/// Handles Connect-Time and Continuous RTT &amp; Bandwidth probes over both <c>SC_MCS_MSGCHANNEL</c>
/// (<c>SEC_AUTODETECT_REQ</c> / <c>SEC_AUTODETECT_RSP</c> / <c>SEC_HEARTBEAT</c>) and Slow-Path Share Data
/// (<c>PDUTYPE2_AUTODETECT_REQUEST</c> / <c>PDUTYPE2_AUTODETECT_RESPONSE</c>).
/// </summary>
internal sealed class RdpAutoDetect
{
    public const byte TypeIdAutodetectRequest = 0x00;
    public const byte TypeIdAutodetectResponse = 0x01;

    public const ushort RttRequestContinuous = 0x0001;
    public const ushort RttRequestConnectTime = 0x1001;
    public const ushort RttResponseType = 0x0000;

    public const ushort BwStartContinuous = 0x0014;
    public const ushort BwStartTunnel = 0x0114;
    public const ushort BwStartConnectTime = 0x1014;
    public const ushort BwPayloadRequestType = 0x0002;

    public const ushort BwStopConnectTime = 0x002B;
    public const ushort BwStopContinuous = 0x0429;
    public const ushort BwStopTunnel = 0x0629;

    public const ushort BwResultsConnectTime = 0x0003;
    public const ushort BwResultsContinuous = 0x000B;
    public const ushort NetCharSyncResponseType = 0x0018;

    public const ushort NetCharResultsBaseRttAvgRtt = 0x0840;
    public const ushort NetCharResultsBwAvgRtt = 0x0880;
    public const ushort NetCharResultsBaseRttBwAvgRtt = 0x08C0;

    private readonly Action<uint, uint, uint>? _onMetricsUpdated;
    private ulong _bandwidthMeasureStartTickMs;
    private uint _bandwidthMeasureByteCount;
    private bool _bandwidthMeasureStarted;
    private uint _detectedBandwidthKbps;
    private uint _detectedAverageRttMs;
    private uint _detectedBaseRttMs;

    public RdpAutoDetect(Action<uint, uint, uint>? onMetricsUpdated = null)
    {
        _onMetricsUpdated = onMetricsUpdated;
    }

    public bool BandwidthMeasureStarted => _bandwidthMeasureStarted;
    public uint BandwidthMeasureByteCount => _bandwidthMeasureByteCount;
    public uint DetectedBandwidthKbps => _detectedBandwidthKbps;
    public uint DetectedAverageRttMs => _detectedAverageRttMs;
    public uint DetectedBaseRttMs => _detectedBaseRttMs;

    /// <summary>
    /// Accumulates inbound TPKT and FastPath frame byte lengths while a Continuous Bandwidth Measurement
    /// (<c>0x0014</c> .. <c>0x0429</c>/<c>0x0629</c>) is active.
    /// </summary>
    public void RecordInboundFrameBytes(int frameByteLength)
    {
        if (_bandwidthMeasureStarted && frameByteLength > 0)
            AddMeasuredBytes((uint)frameByteLength);
    }

    /// <summary>
    /// Unwraps and processes an inbound <c>MCS_MSGCHANNEL</c> payload carrying a Basic or Standard RDP Security Header.
    /// Safely ignores <c>SEC_HEARTBEAT</c> (<c>0x4000</c>) without error.
    /// </summary>
    public bool TryProcessMessageChannelPayload(
        ReadOnlySpan<byte> mcsPayload,
        IRdpSecurityLayer? securityLayer,
        ulong nowTickMs,
        out byte[]? responseBody)
    {
        responseBody = null;
        if (mcsPayload.Length < 4)
            return false;

        ushort secFlags = BinaryPrimitives.ReadUInt16LittleEndian(mcsPayload[0..2]);
        ReadOnlySpan<byte> body;

        if (securityLayer is { IsEncrypted: true } && (secFlags & RdpActivationAndPdu.SecEncrypt) != 0)
        {
            byte[] copy = mcsPayload.ToArray();
            ReadOnlySpan<byte> unwrapped = copy;
            if (!securityLayer.TryUnwrapSlowPathPayload(ref unwrapped, expectSecurityHeader: true, out secFlags))
                return false;
            body = unwrapped;
        }
        else
        {
            if ((secFlags & RdpActivationAndPdu.SecEncrypt) != 0)
                return false;
            body = mcsPayload[4..];
        }

        if ((secFlags & RdpActivationAndPdu.SecAutodetectReq) != 0)
            return TryProcessRequestPdu(body, nowTickMs, out responseBody);

        if ((secFlags & RdpActivationAndPdu.SecAutodetectRsp) != 0)
            return TryProcessResponsePdu(body);

        if ((secFlags & RdpActivationAndPdu.SecHeartbeat) != 0)
            return true;

        return true;
    }

    /// <summary>
    /// Processes an Auto-Detect Request PDU (<c>TYPE_ID_AUTODETECT_REQUEST = 0x00</c>).
    /// </summary>
    public bool TryProcessRequestPdu(ReadOnlySpan<byte> pdu, ulong nowTickMs, out byte[]? responseBody)
    {
        responseBody = null;
        if (pdu.Length < 6)
            return false;

        byte headerLength = pdu[0];
        byte headerTypeId = pdu[1];
        if (headerTypeId != TypeIdAutodetectRequest)
            return false;

        ushort sequenceNumber = BinaryPrimitives.ReadUInt16LittleEndian(pdu[2..4]);
        ushort requestType = BinaryPrimitives.ReadUInt16LittleEndian(pdu[4..6]);

        switch (requestType)
        {
            case RttRequestContinuous:
            case RttRequestConnectTime:
            {
                if (headerLength != 0x06)
                    return false;

                responseBody = BuildRttMeasureResponse(sequenceNumber);
                return true;
            }

            case BwStartContinuous:
            case BwStartTunnel:
            case BwStartConnectTime:
            {
                if (headerLength != 0x06)
                    return false;

                _bandwidthMeasureStartTickMs = nowTickMs;
                _bandwidthMeasureByteCount = 0u;
                if (requestType == BwStartContinuous)
                    _bandwidthMeasureStarted = true;
                return true;
            }

            case BwPayloadRequestType:
            {
                if (headerLength != 0x08 || pdu.Length < 8)
                    return false;

                ushort payloadLength = BinaryPrimitives.ReadUInt16LittleEndian(pdu[6..8]);
                if (pdu.Length < 8 + payloadLength)
                    return false;

                // mstsc & FreeRDP 3.34.2 rule: include the 8-byte headerLength in byteCount so Windows
                // Connect-Time auto-detection completes immediately without a 5-second fallback stall.
                AddMeasuredBytes((uint)headerLength + payloadLength);
                return true;
            }

            case BwStopConnectTime:
            case BwStopContinuous:
            case BwStopTunnel:
            {
                ushort payloadLength = 0;
                if (requestType == BwStopConnectTime)
                {
                    if (headerLength != 0x08 || pdu.Length < 8)
                        return false;
                    payloadLength = BinaryPrimitives.ReadUInt16LittleEndian(pdu[6..8]);
                    if (pdu.Length < 8 + payloadLength)
                        return false;

                    if (payloadLength > 0)
                        AddMeasuredBytes((uint)headerLength + payloadLength);
                }
                else
                {
                    if (headerLength != 0x06)
                        return false;
                    _bandwidthMeasureStarted = false;
                }

                uint timeDeltaMs = nowTickMs >= _bandwidthMeasureStartTickMs
                    ? (uint)Math.Min(uint.MaxValue, nowTickMs - _bandwidthMeasureStartTickMs)
                    : 0u;
                ushort responseType = requestType == BwStopConnectTime
                    ? BwResultsConnectTime
                    : BwResultsContinuous;

                responseBody = BuildBandwidthMeasureResults(sequenceNumber, responseType, timeDeltaMs, _bandwidthMeasureByteCount);
                return true;
            }

            case NetCharResultsBaseRttAvgRtt:
            {
                if (headerLength != 0x0E || pdu.Length < 14)
                    return false;

                _detectedBaseRttMs = BinaryPrimitives.ReadUInt32LittleEndian(pdu[6..10]);
                _detectedAverageRttMs = BinaryPrimitives.ReadUInt32LittleEndian(pdu[10..14]);
                NotifyMetricsUpdated();
                return true;
            }

            case NetCharResultsBwAvgRtt:
            {
                if (headerLength != 0x0E || pdu.Length < 14)
                    return false;

                _detectedBandwidthKbps = BinaryPrimitives.ReadUInt32LittleEndian(pdu[6..10]);
                _detectedAverageRttMs = BinaryPrimitives.ReadUInt32LittleEndian(pdu[10..14]);
                NotifyMetricsUpdated();
                return true;
            }

            case NetCharResultsBaseRttBwAvgRtt:
            {
                if (headerLength != 0x12 || pdu.Length < 18)
                    return false;

                _detectedBaseRttMs = BinaryPrimitives.ReadUInt32LittleEndian(pdu[6..10]);
                _detectedBandwidthKbps = BinaryPrimitives.ReadUInt32LittleEndian(pdu[10..14]);
                _detectedAverageRttMs = BinaryPrimitives.ReadUInt32LittleEndian(pdu[14..18]);
                NotifyMetricsUpdated();
                return true;
            }

            default:
                return false;
        }
    }

    /// <summary>
    /// Processes an Auto-Detect Response PDU (<c>TYPE_ID_AUTODETECT_RESPONSE = 0x01</c>).
    /// </summary>
    public bool TryProcessResponsePdu(ReadOnlySpan<byte> pdu)
    {
        if (pdu.Length < 6)
            return false;

        byte headerLength = pdu[0];
        byte headerTypeId = pdu[1];
        if (headerTypeId != TypeIdAutodetectResponse)
            return false;

        ushort responseType = BinaryPrimitives.ReadUInt16LittleEndian(pdu[4..6]);
        switch (responseType)
        {
            case RttResponseType:
                return headerLength == 0x06;

            case BwResultsConnectTime:
            case BwResultsContinuous:
                return headerLength == 0x0E && pdu.Length >= 14;

            case NetCharSyncResponseType:
            {
                if (headerLength != 0x0E || pdu.Length < 14)
                    return false;
                _detectedBandwidthKbps = BinaryPrimitives.ReadUInt32LittleEndian(pdu[6..10]);
                _detectedAverageRttMs = BinaryPrimitives.ReadUInt32LittleEndian(pdu[10..14]);
                NotifyMetricsUpdated();
                return true;
            }

            default:
                return false;
        }
    }

    public static byte[] BuildRttMeasureResponse(ushort sequenceNumber)
    {
        byte[] rsp = new byte[6];
        rsp[0] = 0x06;
        rsp[1] = TypeIdAutodetectResponse;
        BinaryPrimitives.WriteUInt16LittleEndian(rsp.AsSpan(2, 2), sequenceNumber);
        BinaryPrimitives.WriteUInt16LittleEndian(rsp.AsSpan(4, 2), RttResponseType);
        return rsp;
    }

    public static byte[] BuildBandwidthMeasureResults(ushort sequenceNumber, ushort responseType, uint timeDeltaMs, uint byteCount)
    {
        byte[] rsp = new byte[14];
        rsp[0] = 0x0E;
        rsp[1] = TypeIdAutodetectResponse;
        BinaryPrimitives.WriteUInt16LittleEndian(rsp.AsSpan(2, 2), sequenceNumber);
        BinaryPrimitives.WriteUInt16LittleEndian(rsp.AsSpan(4, 2), responseType);
        BinaryPrimitives.WriteUInt32LittleEndian(rsp.AsSpan(6, 4), timeDeltaMs);
        BinaryPrimitives.WriteUInt32LittleEndian(rsp.AsSpan(10, 4), byteCount);
        return rsp;
    }

    private void AddMeasuredBytes(uint delta)
    {
        ulong sum = (ulong)_bandwidthMeasureByteCount + delta;
        _bandwidthMeasureByteCount = sum > uint.MaxValue ? uint.MaxValue : (uint)sum;
    }

    private void NotifyMetricsUpdated()
    {
        _onMetricsUpdated?.Invoke(_detectedBandwidthKbps, _detectedAverageRttMs, _detectedBaseRttMs);
    }
}

using System.Buffers.Binary;
using HvRDP.Memory;

namespace HvRDP.Protocol;

/// <summary>
/// Sans-I/O FastPath Input encoder and FastPath Output / Pointer Cache
/// decoder , including multi-fragment reassembly up to <c>16 MiB</c>
/// and 1/15/16/24/32-bpp XOR+AND mask conversion to BGRA32.
/// </summary>
internal sealed partial class FastPathCodec
{
    private const byte FastPathInputEventScancode = 0x00;
    private const byte FastPathInputEventMouse = 0x01;
    private const byte FastPathInputEventMouseX = 0x02;
    private const byte FastPathInputEventSync = 0x03;
    private const byte FastPathInputEventUnicode = 0x04;
    private const byte FastPathInputEventRelMouse = 0x05;

    private const byte FastPathKbdRelease = 0x01;
    private const byte FastPathKbdExtended = 0x02;
    private const byte FastPathKbdExtended1 = 0x04;

    private const ushort PtrFlagsWheel = 0x0200;
    private const ushort PtrFlagsHWheel = 0x0400;
    private const ushort PtrFlagsMove = 0x0800;
    private const ushort PtrFlagsDown = 0x8000;
    private const ushort PtrFlagsButton1 = 0x1000; // Left
    private const ushort PtrFlagsButton2 = 0x2000; // Right
    private const ushort PtrFlagsButton3 = 0x4000; // Middle

    private const byte UpdateOrders = 0x00;
    private const byte UpdateBitmap = 0x01;
    private const byte UpdatePalette = 0x02;
    private const byte UpdateSynchronize = 0x03;
    private const byte UpdateSurfCmds = 0x04;
    private const byte UpdatePtrNull = 0x05;
    private const byte UpdatePtrDefault = 0x06;
    private const byte UpdatePtrPosition = 0x08;
    private const byte UpdatePtrColor = 0x09;
    private const byte UpdatePtrCached = 0x0A;
    private const byte UpdatePtrNew = 0x0B;
    private const byte UpdatePtrLarge = 0x0C;

    private const byte FragmentSingle = 0x00;
    private const byte FragmentLast = 0x01;
    private const byte FragmentFirst = 0x02;
    private const byte FragmentNext = 0x03;

    private readonly DecodedPointerImage?[] _pointerCache = new DecodedPointerImage?[256];
    private byte[]? _fragBuffer;
    private int _fragLength;
    private byte _fragUpdateCode;
    private bool _fragActive;

    // Classic 12x19 Windows arrow fallback for SYSPTR_DEFAULT when NativeCursorMode == false.
    private static readonly DecodedPointerImage s_defaultSystemArrow = BuildDefaultArrowCursor();

    public void Reset()
    {
        Array.Clear(_pointerCache);
        _fragBuffer = null;
        _fragLength = 0;
        _fragActive = false;
    }

    // Two pointer events are the largest command. Allow for the encrypted header and signature.
    internal const int MaxInputBytes = 2 + 8 + 2 * 7;

    public static byte[] EncodeInputCommand(in OutboundCommand cmd, IRdpSecurityLayer? securityLayer = null)
    {
        Span<byte> buffer = stackalloc byte[MaxInputBytes];
        int written = EncodeInputCommand(cmd, buffer, securityLayer);
        return buffer[..written].ToArray();
    }

    internal static int EncodeInputCommand(in OutboundCommand cmd, Span<byte> destination, IRdpSecurityLayer? securityLayer = null)
    {
        Span<byte> events = stackalloc byte[14];
        byte numEvents;
        int len;

        switch (cmd.Kind)
        {
            case OutboundCommandKind.ScanCode:
            {
                bool ext = cmd.Extended;
                InputRules.NormalizeScanCode(cmd.Code, ref ext);
                byte flags = 0;
                if (!cmd.Down)
                    flags |= FastPathKbdRelease;
                if (ext)
                    flags |= FastPathKbdExtended;

                events[0] = (byte)((FastPathInputEventScancode << 5) | flags);
                events[1] = (byte)(cmd.Code & 0xFF);
                numEvents = 1;
                len = 2;
                break;
            }

            case OutboundCommandKind.PauseKey:
            {
                // Pause/Break atomic PC AT sequence: E1 1D 45 (press) followed by E1 9D C5 (release).
                events[0] = (byte)((FastPathInputEventScancode << 5) | FastPathKbdExtended1);
                events[1] = 0x1D;
                events[2] = (byte)(FastPathInputEventScancode << 5);
                events[3] = 0x45;
                events[4] = (byte)((FastPathInputEventScancode << 5) | FastPathKbdExtended1 | FastPathKbdRelease);
                events[5] = 0x1D;
                events[6] = (byte)((FastPathInputEventScancode << 5) | FastPathKbdRelease);
                events[7] = 0x45;
                numEvents = 4;
                len = 8;
                break;
            }

            case OutboundCommandKind.UnicodeKey:
            {
                byte flags = cmd.Down ? (byte)0 : FastPathKbdRelease;
                events[0] = (byte)((FastPathInputEventUnicode << 5) | flags);
                BinaryPrimitives.WriteUInt16LittleEndian(events[1..3], cmd.Code);
                numEvents = 1;
                len = 3;
                break;
            }

            case OutboundCommandKind.KeyboardSync:
            {
                byte toggleFlags = (byte)(cmd.Toggles & 0x0Fu);
                events[0] = (byte)((FastPathInputEventSync << 5) | toggleFlags);
                numEvents = 1;
                len = 1;
                break;
            }

            case OutboundCommandKind.AbsolutePointer:
            case OutboundCommandKind.RelativePointer:
            {
                bool relative = cmd.Kind == OutboundCommandKind.RelativePointer;
                if (!InputRules.ValidateRelativePointer(cmd.Button, cmd.Down, cmd.Wheel, 1, 1, cmd.HorizontalWheel))
                    return 0;
                bool extended = cmd.Button is HvRdpPointerButton.XButton1 or HvRdpPointerButton.XButton2;
                bool scroll = cmd.Wheel != 0 || cmd.HorizontalWheel != 0;
                byte tag = relative ? FastPathInputEventRelMouse : extended ? FastPathInputEventMouseX : FastPathInputEventMouse;
                ushort x = relative ? unchecked((ushort)cmd.DeltaX) : cmd.X;
                ushort y = relative ? unchecked((ushort)cmd.DeltaY) : cmd.Y;
                // The wheel path returns before applying relative motion.
                bool split = relative && scroll && (x != 0 || y != 0);
                if (split)
                    WritePointer(events, tag, PtrFlagsMove, x, y);
                WritePointer(events[(split ? 7 : 0)..], tag, BuildMousePointerFlags(cmd),
                    split ? (ushort)0 : x, split ? (ushort)0 : y);
                numEvents = (byte)(split ? 2 : 1);
                len = numEvents * 7;
                break;
            }

            default:
                return 0;
        }

        if (securityLayer is { IsEncrypted: true })
            return securityLayer.WrapFastPathInput(numEvents, events[..len], destination);

        Span<byte> packet = destination[..(2 + len)];
        packet[0] = (byte)(numEvents << 2);
        packet[1] = (byte)packet.Length;
        events[..len].CopyTo(packet[2..]);
        return packet.Length;
    }

    public static byte[] WrapFastPathInputEvents(byte numEvents, ReadOnlySpan<byte> eventsPayload, IRdpSecurityLayer? securityLayer = null)
    {
        if (securityLayer is { IsEncrypted: true })
            return securityLayer.WrapFastPathInput(numEvents, eventsPayload);

        int totalLen = 2 + eventsPayload.Length;
        if (totalLen <= 0x7F)
        {
            byte[] pdu = new byte[totalLen];
            pdu[0] = (byte)(numEvents << 2);
            pdu[1] = (byte)totalLen;
            eventsPayload.CopyTo(pdu.AsSpan(2));
            return pdu;
        }
        else
        {
            totalLen = 3 + eventsPayload.Length;
            if (totalLen > 0x7FFF)
                throw new ArgumentOutOfRangeException(nameof(eventsPayload), totalLen, "Fast-Path frame length cannot exceed 32767 bytes.");
            byte[] pdu = new byte[totalLen];
            pdu[0] = (byte)(numEvents << 2);
            BinaryPrimitives.WriteUInt16BigEndian(pdu.AsSpan(1, 2), (ushort)(0x8000 | totalLen));
            eventsPayload.CopyTo(pdu.AsSpan(3));
            return pdu;
        }
    }
}

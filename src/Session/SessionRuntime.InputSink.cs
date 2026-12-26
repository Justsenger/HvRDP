using HvRDP.Memory;

namespace HvRDP;

internal sealed partial class SessionRuntime
{
    private sealed class InputSinkImpl(SessionRuntime owner) : IHvRdpInputSink
    {
        public bool SupportsRelativePointer =>
            Volatile.Read(ref owner._connected) != 0 &&
            owner.SupportsInputFeature(0x0080);

        public bool SupportsUnicodeInput =>
            Volatile.Read(ref owner._connected) != 0 &&
            owner.SupportsInputFeature(0x0010);

        public bool NativeCursorMode
        {
            get => owner._compositor.NativeCursorMode;
            set
            {
                owner._compositor.NativeCursorMode = value;
                owner.NotifyCursorStateChangedCore();
            }
        }

        public bool SendScanCode(ushort scanCode, bool extended, bool down)
        {
            if (!owner.CanAcceptDisplayInput)
                return false;
            return owner._run.Outbound.TryEnqueueScanCode(scanCode, extended, down);
        }

        public bool SendScanCodes(ReadOnlySpan<HvRdpKeyEvent> events)
        {
            if (!owner.CanAcceptDisplayInput)
                return false;
            return owner._run.Outbound.TryEnqueueScanCodes(events);
        }

        public bool SendUnicodeKey(ushort utf16CodeUnit, bool down)
        {
            if (!owner._options.EnhancedMode || utf16CodeUnit == 0 || !SupportsUnicodeInput || !owner.CanAcceptDisplayInput)
                return false;
            return owner._run.Outbound.TryEnqueue(new OutboundCommand
            {
                Kind = OutboundCommandKind.UnicodeKey,
                Code = utf16CodeUnit,
                Down = down,
            });
        }

        public bool SendPause()
        {
            if (!owner.CanAcceptDisplayInput)
                return false;
            return owner._run.Outbound.TryEnqueue(new OutboundCommand
            {
                Kind = OutboundCommandKind.PauseKey,
            });
        }

        public bool SynchronizeKeyboard(HvRdpKeyboardToggleState toggles)
        {
            if (!owner.FastInputAvailable || ((uint)toggles & ~0xFu) != 0 || Volatile.Read(ref owner._connected) == 0 || Volatile.Read(ref owner._disposed) != 0)
                return false;
            return owner._run.Outbound.TryEnqueue(new OutboundCommand
            {
                Kind = OutboundCommandKind.KeyboardSync,
                Toggles = (uint)toggles,
            });
        }

        public bool SendPointer(ushort x, ushort y, HvRdpPointerButton button = HvRdpPointerButton.None, bool down = false, short wheel = 0, short horizontalWheel = 0)
        {
            if (!owner.CanAcceptDisplayInput)
                return false;
            if (!owner.PointerSupported(button, horizontalWheel)) return false;
            if (down) Volatile.Write(ref owner._pointerActivity, 1);
            return owner._run.Outbound.TryEnqueueAbsolutePointer(
                x,
                y,
                button,
                down,
                wheel,
                Volatile.Read(ref owner._desktop.Width),
                Volatile.Read(ref owner._desktop.Height), horizontalWheel);
        }

        public bool SendRelativePointer(short dx, short dy, HvRdpPointerButton button = HvRdpPointerButton.None, bool down = false, short wheel = 0, short horizontalWheel = 0)
        {
            if (!owner._options.EnhancedMode || !SupportsRelativePointer || !owner.CanAcceptDisplayInput)
                return false;
            if (!owner.PointerSupported(button, horizontalWheel)) return false;
            if (down) Volatile.Write(ref owner._pointerActivity, 1);
            return owner._run.Outbound.TryEnqueueRelativePointer(
                dx,
                dy,
                button,
                down,
                wheel,
                Volatile.Read(ref owner._desktop.Width),
                Volatile.Read(ref owner._desktop.Height), horizontalWheel);
        }

        public bool RequestResize(int width, int height, uint desktopScale = 100)
        {
            if (!owner._options.EnhancedMode ||
                Volatile.Read(ref owner._connected) == 0 ||
                Volatile.Read(ref owner._disposed) != 0 ||
                width < HvRdpLimits.MinDesktopDimension || width > HvRdpLimits.MaxSurfaceDimension ||
                height < HvRdpLimits.MinDesktopDimension || height > HvRdpLimits.MaxSurfaceDimension ||
                (long)width * height * 4L > HvRdpLimits.MaxFrameBufferBytes ||
                desktopScale < HvRdpLimits.MinDesktopScale || desktopScale > HvRdpLimits.MaxDesktopScale)
            {
                return false;
            }

            int evenWidth = width & ~1;
            if (evenWidth < HvRdpLimits.MinDesktopDimension)
                evenWidth = HvRdpLimits.MinDesktopDimension;

            lock (owner._desktop.Gate)
            {
                // CAPS may arrive before the outbound loop resumes after a reconnect.
                if (owner._desktop.BudgetLimited && owner._dispChannel!.TryUpdateReconnectTarget(evenWidth, height, desktopScale))
                    return true;

                return owner._run.Outbound.TryEnqueue(new OutboundItem
                {
                    Kind = OutboundItem.Operation.DisplayResize,
                    Width = evenWidth,
                    Height = height,
                    Scale = desktopScale,
                });
            }
        }
    }
}

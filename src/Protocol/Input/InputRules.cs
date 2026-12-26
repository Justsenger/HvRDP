namespace HvRDP.Protocol;

internal static class InputRules
{
    /// <summary>
    /// Normalizes PC AT scan codes before transmission:
    /// Right Shift (<c>0x36</c>) and NumLock (<c>0x45</c>) MUST NOT set <c>KBDFLAGS_EXTENDED</c>,
    /// because Windows virtual machines ignore <c>0xE036</c> and <c>0xE045</c>.
    /// </summary>
    public static void NormalizeScanCode(ushort scanCode, ref bool extended)
    {
        if (scanCode is 0x36 or 0x45)
            extended = false;
    }

    public static bool ValidateAndClampPointer(
        ref ushort x,
        ref ushort y,
        HvRdpPointerButton button,
        bool down,
        short wheel,
        int desktopWidth,
        int desktopHeight,
        short horizontalWheel = 0)
    {
        if (!ValidateRelativePointer(button, down, wheel, desktopWidth, desktopHeight, horizontalWheel))
            return false;

        bool isButtonRelease = button != HvRdpPointerButton.None && !down;
        if (!isButtonRelease && (x >= desktopWidth || y >= desktopHeight))
            return false;

        // button-UP releases outside current dimensions after a window shrink are allowed and clamped.
        if (x >= desktopWidth)
            x = (ushort)(desktopWidth - 1);
        if (y >= desktopHeight)
            y = (ushort)(desktopHeight - 1);
        return true;
    }

    public static bool ValidateRelativePointer(
        HvRdpPointerButton button,
        bool down,
        short wheel,
        int desktopWidth,
        int desktopHeight,
        short horizontalWheel = 0)
    {
        if (desktopWidth <= 0 || desktopHeight <= 0)
            return false;
        if (button is not (HvRdpPointerButton.None or HvRdpPointerButton.Left or HvRdpPointerButton.Right or HvRdpPointerButton.Middle
            or HvRdpPointerButton.XButton1 or HvRdpPointerButton.XButton2))
            return false;
        if (wheel is < -255 or > 255 || horizontalWheel is < -255 or > 255 || (wheel != 0 && horizontalWheel != 0))
            return false;
        if ((wheel != 0 || horizontalWheel != 0) && button != HvRdpPointerButton.None)
            return false;
        if (down && button == HvRdpPointerButton.None)
            return false;
        return true;
    }
}

namespace HvRDP;

/// <summary>
/// Keyboard lock-key toggle flags synchronized with the virtual machine.
/// </summary>
[Flags]
public enum HvRdpKeyboardToggleState : uint
{
    /// <summary>No lock keys active.</summary>
    None = 0,
    /// <summary>Scroll Lock active.</summary>
    ScrollLock = 1,
    /// <summary>Num Lock active.</summary>
    NumLock = 2,
    /// <summary>Caps Lock active.</summary>
    CapsLock = 4,
    /// <summary>Kana Lock active.</summary>
    KanaLock = 8,
}

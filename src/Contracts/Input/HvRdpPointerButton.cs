namespace HvRDP;

/// <summary>
/// Mouse button identifier for pointer input events.
/// </summary>
public enum HvRdpPointerButton : byte
{
    /// <summary>No button state change (movement or wheel only).</summary>
    None = 0,
    /// <summary>Primary (left) mouse button.</summary>
    Left = 1,
    /// <summary>Secondary (right) mouse button.</summary>
    Right = 2,
    /// <summary>Middle (wheel) mouse button.</summary>
    Middle = 4,
    /// <summary>First extended side button (back).</summary>
    XButton1 = 8,
    /// <summary>Second extended side button (forward).</summary>
    XButton2 = 16,
}

namespace HvRDP;

/// <summary>
/// Single PC/AT keyboard scan-code transition.
/// </summary>
/// <param name="ScanCode">8-bit make scan code.</param>
/// <param name="Extended">Indicates an <c>E0</c>-prefixed extended key.</param>
/// <param name="Down">Indicates key press (<see langword="true"/>) or key release (<see langword="false"/>).</param>
public readonly record struct HvRdpKeyEvent(ushort ScanCode, bool Extended, bool Down);

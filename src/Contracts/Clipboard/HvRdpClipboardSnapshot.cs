namespace HvRDP;

/// <summary>
/// Multi-format clipboard payload exchanged between host and virtual machine.
/// </summary>
/// <param name="Text">Plain Unicode text.</param>
/// <param name="DibBytes"><c>CF_DIB</c> payload without a 14-byte <c>BITMAPFILEHEADER</c>.</param>
/// <param name="HtmlBytes"><c>HTML Format</c> UTF-8 payload.</param>
/// <param name="DibV5Bytes"><c>CF_DIBV5</c> payload.</param>
/// <param name="PngBytes">Raw PNG image bytes.</param>
/// <param name="RtfBytes">Rich Text Format ASCII/UTF-8 bytes.</param>
public sealed record HvRdpClipboardSnapshot(
    string? Text = null,
    ReadOnlyMemory<byte>? DibBytes = null,
    ReadOnlyMemory<byte>? HtmlBytes = null,
    ReadOnlyMemory<byte>? DibV5Bytes = null,
    ReadOnlyMemory<byte>? PngBytes = null,
    ReadOnlyMemory<byte>? RtfBytes = null)
{
    /// <summary>Indicates whether all clipboard format slots are empty.</summary>
    public bool IsEmpty => Text is null && DibBytes is null && HtmlBytes is null &&
        DibV5Bytes is null && PngBytes is null && RtfBytes is null;
}

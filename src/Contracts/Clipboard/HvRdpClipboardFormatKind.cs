namespace HvRDP;

/// <summary>
/// Clipboard data formats supported by <see cref="IHvRdpClipboardEndpoint"/>.
/// </summary>
public enum HvRdpClipboardFormatKind : byte
{
    /// <summary>UTF-16 text (<c>CF_UNICODETEXT</c>).</summary>
    UnicodeText = 1,
    /// <summary>Device-independent bitmap (<c>CF_DIB</c>).</summary>
    Dib = 2,
    /// <summary>UTF-8 HTML clipboard fragment (<c>HTML Format</c>).</summary>
    HtmlFormat = 4,
    /// <summary>Extended bitmap header with alpha/color space (<c>CF_DIBV5</c>).</summary>
    DibV5 = 8,
    /// <summary>PNG image payload (<c>PNG</c>).</summary>
    Png = 16,
    /// <summary>Rich Text Format payload (<c>Rich Text Format</c>).</summary>
    Rtf = 32,
}

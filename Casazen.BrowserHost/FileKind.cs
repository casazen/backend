using System.Text;

namespace Casazen.BrowserHost;

/// <summary>What a downloaded file really is, from its first bytes: the name and the type the site declares prove nothing.</summary>
internal sealed record FileKind(string Name, string ContentType)
{
    private static readonly FileKind Pdf = new("pdf", "application/pdf");
    private static readonly FileKind Spreadsheet = new("xlsx", "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet");
    private static readonly FileKind Zip = new("zip", "application/zip");
    private static readonly FileKind Xml = new("xml", "application/xml");
    private static readonly FileKind Csv = new("csv", "text/csv");
    private static readonly FileKind Text = new("txt", "text/plain");

    public static FileKind? Of(byte[] content)
    {
        var start = content.AsSpan(0, Math.Min(content.Length, 4096));
        if (start.StartsWith("%PDF-"u8))
            return Pdf;
        if (start.StartsWith("PK\u0003\u0004"u8))
            return start.IndexOf("[Content_Types].xml"u8) >= 0 && content.AsSpan().IndexOf("xl/"u8) >= 0 ? Spreadsheet : Zip;
        if (start.IsEmpty || start.Contains((byte)0))
            return null;

        var text = Encoding.Latin1.GetString(start).TrimStart('\u00ef', '\u00bb', '\u00bf', ' ', '\r', '\n', '\t');
        if (text.StartsWith("<?xml", StringComparison.OrdinalIgnoreCase))
            return Xml;
        // Anything else that opens with a tag is a page of the site, not the file that was asked for.
        if (text.StartsWith('<'))
            return null;

        var line = text.Split('\n')[0];
        return line.Contains(';') || line.Contains(',') || line.Contains('\t') ? Csv : Text;
    }
}

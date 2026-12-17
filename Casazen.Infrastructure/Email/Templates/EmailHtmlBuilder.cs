using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Unicode;
using Casazen.Core.Utilities;

namespace Casazen.Infrastructure.Email.Templates;

/// <summary>
/// Small email template engine: a fixed HTML layout plus blocks whose texts come from <see cref="EmailTexts"/> in the
/// requested culture. Texts are trusted markup; every dynamic value (names, notes, property, links) is HTML-encoded
/// before it is placed in the text, so user input can never add markup or links to an email (A4-08, A5-33).
/// </summary>
/// <remarks>
/// <b>The guest variant (E50/F01/US03/T01, NF-155, D3).</b> <c>new EmailHtmlBuilder(culture, branding)</c> is the layout of an e-mail to a guest with the brand of its host: a header bar
/// in the primary color of the host's showcase with its logo (<c>https</c> only, the name as alt text, bounded in size) and its name, buttons in the same color with the text that
/// reads better on it, a small «powered by CasaZen» footer instead of the CasaZen one, and, on the <see cref="EmailContent"/> it builds, the name of the host as the sender's display name
/// and the host as reply-to. The brand is cleaned first (<see cref="GuestEmailBranding.Cleaned"/>: a hostile logo, color or name is dropped) and every value is HTML-encoded. With no
/// brand (<c>null</c>, or nothing usable in it) the e-mail is the CasaZen one, <b>byte for byte</b> what it always was: the e-mails of the host, of the staff and of the suppliers never
/// get one.
/// </remarks>
public sealed class EmailHtmlBuilder(CultureInfo culture)
{
    private const string MutedStyle = "font-size:13px;color:#71717a;";
    private const string CodeStyle = "font-size:22px;letter-spacing:2px;";

    private static readonly HtmlEncoder Encoder = HtmlEncoder.Create(UnicodeRanges.All);

    private readonly StringBuilder _body = new();

    private readonly GuestEmailBranding? _branding;

    public EmailHtmlBuilder(CultureInfo culture, GuestEmailBranding? branding)
        : this(culture)
    {
        _branding = branding?.Cleaned() is { IsEmpty: false } cleaned ? cleaned : null;
    }

    public CultureInfo Culture { get; } = culture;

    public static string Encode(string? value) => string.IsNullOrEmpty(value) ? string.Empty : Encoder.Encode(value);

    public EmailHtmlBuilder Heading(string key, params object?[] args) =>
        Append($"<h1 style=\"font-size:20px;\">{Format(key, args)}</h1>");

    public EmailHtmlBuilder Paragraph(string key, params object?[] args) => Append($"<p>{Format(key, args)}</p>");

    public EmailHtmlBuilder Muted(string key, params object?[] args) =>
        Append($"<p style=\"{MutedStyle}\">{Format(key, args)}</p>");

    public EmailHtmlBuilder Code(string? value) => Append($"<p><strong style=\"{CodeStyle}\">{Encode(value)}</strong></p>");

    public EmailHtmlBuilder GuestWords(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return this;

        var lines = value.Trim().Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n').Select(Encode);
        return Append(
            "<p style=\"margin:16px 0;padding:12px 14px;background:#f4f2ee;border-radius:10px;font-style:italic;color:#3f3a33;\">"
            + $"&ldquo;{string.Join("<br />", lines)}&rdquo;</p>");
    }

    public EmailHtmlBuilder Quote(string labelKey, string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return this;

        var lines = value.Trim().Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n').Select(Encode);
        return Append(
            "<p style=\"margin:16px 0;padding:12px;background:#f4f4f5;border-radius:8px;\">"
            + $"<strong>{Text(labelKey)}</strong><br />{string.Join("<br />", lines)}</p>");
    }

    public EmailHtmlBuilder List(IEnumerable<(string Key, object?[] Args)> lines)
    {
        var items = lines.Select(line => $"<li>{Format(line.Key, line.Args)}</li>").ToList();
        return items.Count == 0
            ? this
            : Append($"<ul style=\"padding-left:20px;\">{string.Concat(items)}</ul>");
    }

    public EmailHtmlBuilder ValueList(IEnumerable<string?> values)
    {
        var items = values
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => $"<li>{Encode(value)}</li>")
            .ToList();
        return items.Count == 0
            ? this
            : Append($"<ul style=\"padding-left:20px;\">{string.Concat(items)}</ul>");
    }

    public EmailHtmlBuilder LinkList(IEnumerable<(string Label, string Url, string? Detail)> items)
    {
        var rows = items
            .Select(item => $"<li><a href=\"{EncodeUrl(item.Url)}\">{Encode(item.Label)}</a>"
                            + (string.IsNullOrWhiteSpace(item.Detail) ? string.Empty : $" — {Encode(item.Detail)}")
                            + "</li>")
            .ToList();
        return rows.Count == 0
            ? this
            : Append($"<ul style=\"padding-left:20px;\">{string.Concat(rows)}</ul>");
    }

    // Only for markup another renderer already encoded value by value (the sender footer of a promotional e-mail, MarketingEmailFooter).
    public EmailHtmlBuilder Trusted(string html) => Append(html);

    public EmailHtmlBuilder Button(string key, string url) =>
        Append(
            $"<p><a href=\"{EncodeUrl(url)}\" style=\"display:inline-block;padding:12px 20px;background:{Accent};"
            + $"color:{AccentText};text-decoration:none;border-radius:6px;font-weight:bold;\">{Text(key)}</a></p>");

    // A remote picture is shown only over https: a plain http one would be blocked or leak the reading of the e-mail.
    public EmailHtmlBuilder Photo(string? url, string? alt)
    {
        if (!Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
            return this;
        return Append($"<img src=\"{Encode(uri.AbsoluteUri)}\" alt=\"{Encode(alt)}\" width=\"560\" "
            + "style=\"display:block;width:100%;max-width:560px;height:auto;max-height:220px;object-fit:cover;border:0;border-radius:14px;margin:0 0 18px;\" />");
    }

    public EmailHtmlBuilder Pill(string key, params object?[] args) =>
        Append("<p style=\"margin:0 0 12px;\"><span style=\"display:inline-block;padding:5px 12px;border-radius:99px;background:#eaf7ee;"
            + $"color:#166534;font-size:13px;font-weight:bold;\">{Format(key, args)}</span></p>");

    public EmailHtmlBuilder NoticePill(string key, params object?[] args) =>
        Append("<p style=\"margin:0 0 12px;\"><span style=\"display:inline-block;padding:5px 12px;border-radius:99px;background:#fef4e2;"
            + $"color:#8a4b05;font-size:13px;font-weight:bold;\">{Format(key, args)}</span></p>");

    // Two side-by-side choices for one decision: the primary in the action colour, the other outlined.
    public EmailHtmlBuilder ChoiceButtons(string primaryKey, string primaryUrl, string secondaryKey, string secondaryUrl) =>
        Append("<table role=\"presentation\" style=\"width:100%;border-collapse:separate;border-spacing:0;margin:18px 0;\"><tr>"
            + $"<td style=\"width:58%;padding-right:6px;\"><a href=\"{EncodeUrl(primaryUrl)}\" style=\"display:block;text-align:center;padding:15px 20px;background:#c2410c;"
            + $"color:#ffffff;text-decoration:none;border-radius:12px;font-size:17px;font-weight:bold;\">{Text(primaryKey)}</a></td>"
            + $"<td style=\"padding-left:6px;\"><a href=\"{EncodeUrl(secondaryUrl)}\" style=\"display:block;text-align:center;padding:14px 20px;border:1.5px solid #cfc9bf;"
            + $"color:#1c1a17;text-decoration:none;border-radius:12px;font-size:17px;font-weight:600;\">{Text(secondaryKey)}</a></td></tr></table>");

    public EmailHtmlBuilder Title(string key, params object?[] args) =>
        Append($"<h1 style=\"margin:0 0 12px;font-family:Georgia,'Times New Roman',serif;font-size:26px;line-height:1.2;font-weight:600;\">{Format(key, args)}</h1>");

    public EmailHtmlBuilder Amounts(IEnumerable<(string Label, string Amount)> lines, string totalKey, string total)
    {
        const string cell = "padding:10px 0;border-top:1px solid #e4e4e7;";
        const string sum = "padding:10px 0;border-top:2px solid #18181b;font-weight:bold;";
        var rows = lines.Select(line =>
            $"<tr><td style=\"{cell}color:#52525b;\">{Encode(line.Label)}</td><td style=\"{cell}text-align:right;\">{Encode(line.Amount)}</td></tr>");
        return Append("<table role=\"presentation\" style=\"width:100%;border-collapse:collapse;font-size:15px;margin:16px 0;\">"
            + string.Concat(rows)
            + $"<tr><td style=\"{sum}\">{Text(totalKey)}</td><td style=\"{sum}text-align:right;font-size:18px;\">{Encode(total)}</td></tr></table>");
    }

    // The payment button keeps the portal's pay colour whatever the host brand, so the guest recognises the same action in both places.
    public EmailHtmlBuilder PayButton(string key, string url, params object?[] args) =>
        Append($"<p style=\"margin:18px 0;\"><a href=\"{EncodeUrl(url)}\" style=\"display:block;text-align:center;padding:15px 20px;background:#c2410c;"
            + $"color:#ffffff;text-decoration:none;border-radius:12px;font-size:17px;font-weight:bold;\">{Format(key, args)}</a></p>");

    public EmailHtmlBuilder Panel(string key, string linkKey, string url) =>
        Append("<p style=\"margin:16px 0;padding:14px;border-radius:12px;background:#f4f4f5;font-size:14px;\">"
            + $"{Text(key)} <a href=\"{EncodeUrl(url)}\" style=\"font-weight:bold;color:#9a3412;\">{Text(linkKey)}</a></p>");

    public EmailHtmlBuilder LinkFallback(string key, string url)
    {
        var encoded = EncodeUrl(url);
        return Append($"<p style=\"{MutedStyle}\">{Text(key)}<br /><a href=\"{encoded}\">{encoded}</a></p>");
    }

    public string FormatDate(DateTime date) => date.ToString(Text("Format_Date"), Culture);

    public string FormatInstant(DateTime utc)
    {
        var asUtc = utc.Kind == DateTimeKind.Utc ? utc : DateTime.SpecifyKind(utc, DateTimeKind.Utc);
        return TimeZoneInfo.ConvertTimeFromUtc(asUtc, RomeCalendar.TimeZone).ToString(Text("Format_DateTime"), Culture);
    }

    public EmailContent Build(string subjectKey, params object?[] subjectArgs)
    {
        var subject = SingleLine(string.Format(Culture, Text(subjectKey), subjectArgs.Select(ToText).ToArray<object?>()));
        var html =
            "<!DOCTYPE html>\n"
            + $"<html lang=\"{Culture.TwoLetterISOLanguageName}\">\n"
            + "<head><meta charset=\"utf-8\" /><meta name=\"viewport\" content=\"width=device-width, initial-scale=1\" />"
            + $"<title>{Encode(subject)}</title></head>\n"
            + "<body style=\"font-family:Arial,sans-serif;color:#18181b;line-height:1.5;\">\n"
            + BrandHeader()
            + _body
            + $"<p style=\"font-size:12px;color:#a1a1aa;\">{Text(_branding is null ? "Layout_Footer" : "Layout_PoweredBy")}</p>\n"
            + "</body>\n</html>\n";

        return new EmailContent(subject, html, _branding?.ReplyTo) { FromName = _branding?.Name };
    }

    /// <summary>The color of the buttons (and of the header) of this e-mail: the one of the host's brand, otherwise the CasaZen blue they have always had.</summary>
    private string Accent => _branding?.Accent ?? GuestEmailBranding.DefaultAccent;

    private string AccentText => _branding?.AccentText ?? GuestEmailBranding.DefaultAccentText;

    /// <summary>
    /// The bar at the top of an e-mail with the brand of a host: its logo, on a white chip so that any logo reads on any color (an <c>https</c> address only, the name as alt text, at most
    /// 40 pixels high and 160 wide), and its name, on the primary color. Nothing for an e-mail without a brand, or with a brand that has neither a logo nor a name.
    /// </summary>
    private string BrandHeader()
    {
        if (_branding is not { } brand || (brand.Name is null && brand.LogoUrl is null))
            return string.Empty;

        var logo = brand.LogoUrl is null
            ? string.Empty
            : "<span style=\"display:inline-block;background:#ffffff;padding:6px;border-radius:6px;margin-right:12px;vertical-align:middle;\">"
              + $"<img src=\"{Encode(brand.LogoUrl)}\" alt=\"{Encode(brand.Name)}\" height=\"40\" "
              + "style=\"display:block;max-height:40px;max-width:160px;width:auto;height:auto;border:0;\" /></span>";
        var name = brand.Name is null
            ? string.Empty
            : $"<span style=\"font-size:18px;font-weight:bold;vertical-align:middle;\">{Encode(brand.Name)}</span>";

        return $"<div style=\"background:{brand.Accent};color:{brand.AccentText};padding:14px 20px;border-radius:8px;margin-bottom:20px;\">{logo}{name}</div>\n";
    }

    private string Text(string key) => EmailTexts.Get(key, Culture);

    private string Format(string key, object?[] args) =>
        string.Format(Culture, Text(key), args.Select(arg => (object?)Encode(ToText(arg))).ToArray());

    private string ToText(object? value) => value switch
    {
        null => string.Empty,
        DateTime date => FormatDate(date),
        IFormattable formattable => formattable.ToString(null, Culture),
        _ => value.ToString() ?? string.Empty,
    };

    private static string EncodeUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
            throw new ArgumentException("Email links must be absolute http(s) URLs.", nameof(url));

        return Encode(url);
    }

    private static string SingleLine(string value) =>
        string.Join(' ', value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

    private EmailHtmlBuilder Append(string html)
    {
        _body.Append(html).Append('\n');
        return this;
    }
}

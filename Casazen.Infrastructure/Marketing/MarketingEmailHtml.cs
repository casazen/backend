using System.Net;
using System.Text;
using AngleSharp.Css.Dom;
using AngleSharp.Dom;
using Casazen.Core.Marketing;
using Ganss.Xss;

namespace Casazen.Infrastructure.Marketing;

// One renderer for the preview and the send, so the host approves what the guest receives. Tables and inline styles only, 600 pixels
// wide: what Gmail, Outlook and Apple Mail draw alike. The sender block and the unsubscribe footer are added at the send, by the campaign.
public static class MarketingEmailHtml
{
    // The first bytes of every body drawn by this layout: the clients tell a body made by the renderer from a hand-written or older one by it.
    public const string Marker = "<!--cz-email:v2-->";

    private const string Font = "-apple-system,BlinkMacSystemFont,'Segoe UI',Roboto,Helvetica,Arial,sans-serif";
    private const string Ink = "#1f2933";
    private const string Muted = "#52606d";
    private const string Canvas = "#f4f1ec";

    public static string Render(MarketingCreative creative, string propertyName, string? linkUrl) =>
        Render(creative, new MarketingEmailLayout(string.Empty, propertyName, MarketingEmailLayouts.DefaultAccent, null), linkUrl);

    public static string Render(MarketingCreative creative, MarketingEmailLayout layout, string? linkUrl)
    {
        ArgumentNullException.ThrowIfNull(creative);
        ArgumentNullException.ThrowIfNull(layout);
        var accent = MarketingEmailLayouts.AccentOf(layout.AccentColor);
        var eyebrow = layout.Eyebrow?.Trim() ?? string.Empty;
        var brand = layout.BrandName.Trim();
        var html = new StringBuilder(Marker);
        html.Append($"<div style=\"margin:0;padding:24px 12px;background:{Canvas};font-family:{Font};color:{Ink};\">");
        if (creative.Preheader.Length > 0)
        {
            // The preheader is the line the inbox shows after the subject: hidden in the message itself, padded so that the client does not
            // fill the rest of the line with the first words of the body.
            html.Append("<div style=\"display:none;max-height:0;overflow:hidden;mso-hide:all;font-size:1px;line-height:1px;color:transparent;\">")
                .Append(Encode(creative.Preheader))
                .Append(string.Concat(Enumerable.Repeat("&#847;&zwnj;&nbsp;", 40)))
                .Append("</div>");
        }

        html.Append("<table role=\"presentation\" width=\"100%\" cellpadding=\"0\" cellspacing=\"0\" border=\"0\">");
        // No logo yet: an image in a mass e-mail may only be a photo of the org's own, so the brand is written.
        if (brand.Length > 0 && !string.Equals(brand, eyebrow, StringComparison.OrdinalIgnoreCase))
        {
            html.Append($"<tr><td align=\"center\" style=\"padding:0 0 14px 0;font-size:15px;font-weight:700;letter-spacing:0.02em;color:{Ink};\">")
                .Append(Encode(brand)).Append("</td></tr>");
        }

        html.Append("<tr><td align=\"center\">")
            .Append("<table role=\"presentation\" width=\"600\" cellpadding=\"0\" cellspacing=\"0\" border=\"0\" ")
            .Append("style=\"width:100%;max-width:600px;background:#ffffff;border-radius:18px;overflow:hidden;border-collapse:separate;\">");

        if (creative.Media.FirstOrDefault() is { } cover)
        {
            html.Append("<tr><td style=\"padding:0;\">")
                .Append($"<img src=\"{Encode(cover)}\" width=\"600\" alt=\"{Encode(eyebrow.Length > 0 ? eyebrow : brand)}\" ")
                .Append("style=\"display:block;width:100%;max-width:600px;height:auto;border:0;\">")
                .Append("</td></tr>");
        }

        html.Append("<tr><td style=\"padding:32px 36px 8px 36px;\">");
        if (eyebrow.Length > 0)
        {
            html.Append($"<p style=\"margin:0 0 10px 0;font-size:12px;font-weight:600;letter-spacing:0.12em;text-transform:uppercase;color:{accent};\">")
                .Append(Encode(eyebrow)).Append("</p>");
        }

        if (creative.Html is null && creative.Headline.Length > 0)
        {
            html.Append($"<h1 style=\"margin:0 0 18px 0;font-size:28px;line-height:1.25;font-weight:700;color:{Ink};\">")
                .Append(Encode(creative.Headline)).Append("</h1>");
        }

        html.Append("</td></tr><tr><td style=\"padding:0 36px;font-size:16px;line-height:1.65;color:" + Muted + ";\">");
        html.Append(creative.Html ?? Paragraphs(creative.Body));
        html.Append("</td></tr>");

        if (creative.CallToAction.Length > 0 && linkUrl is not null)
        {
            html.Append("<tr><td style=\"padding:28px 36px 8px 36px;\">")
                .Append("<table role=\"presentation\" cellpadding=\"0\" cellspacing=\"0\" border=\"0\"><tr>")
                .Append($"<td style=\"border-radius:999px;background:{accent};\">")
                .Append($"<a href=\"{Encode(linkUrl)}\" style=\"display:inline-block;padding:14px 28px;font-size:16px;font-weight:600;color:#ffffff;text-decoration:none;border-radius:999px;\">")
                .Append(Encode(creative.CallToAction)).Append("</a></td></tr></table></td></tr>");
        }

        if (creative.CreditLines.Count > 0)
        {
            html.Append($"<tr><td style=\"padding:24px 36px 0 36px;font-size:12px;line-height:1.5;color:{Muted};\">")
                .Append(string.Join("<br>", creative.CreditLines.Select(Encode))).Append("</td></tr>");
        }

        html.Append("<tr><td style=\"padding:28px 36px 32px 36px;\">&nbsp;</td></tr>")
            .Append("</table></td></tr></table>");
        if (layout.FooterHtml is { Length: > 0 } footer) html.Append(footer);
        html.Append("</div>");
        return html.ToString();
    }

    // The sender block and the opt-out link go inside the canvas of a body this layout drew, so they sit on its background instead of
    // under it on the client's white; any other body gets them at the end, as before.
    public static string WithFooter(string body, string footer)
    {
        const string close = "</div>";
        var trimmed = body.TrimEnd();
        return trimmed.StartsWith(Marker, StringComparison.Ordinal) && trimmed.EndsWith(close, StringComparison.Ordinal)
            ? trimmed[..^close.Length] + footer + close
            : body + footer;
    }

    public static string Paragraphs(string text)
    {
        var blocks = text.Replace("\r\n", "\n").Split("\n\n", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return string.Concat(blocks.Select(block =>
            "<p style=\"margin:0 0 16px 0;\">" + Encode(block).Replace("\n", "<br>") + "</p>"));
    }

    private static string Encode(string value) => WebUtility.HtmlEncode(value);

    private static readonly HashSet<string> AllowedTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "p", "br", "h1", "h2", "h3", "strong", "b", "em", "i", "u", "s", "a", "ul", "ol", "li", "blockquote", "hr", "img",
        "table", "thead", "tbody", "tr", "td", "th", "div", "span",
    };

    private static readonly HashSet<string> AllowedCss = new(StringComparer.OrdinalIgnoreCase)
    {
        "color", "background-color", "font-size", "font-weight", "font-style", "font-family", "text-align", "text-decoration", "line-height",
        "letter-spacing", "margin", "margin-top", "margin-bottom", "margin-left", "margin-right", "padding", "padding-top", "padding-bottom",
        "padding-left", "padding-right", "border", "border-top", "border-bottom", "border-radius", "width", "max-width", "height", "display",
        "vertical-align",
    };

    private static readonly HashSet<string> DropWithContent = new(StringComparer.OrdinalIgnoreCase)
    {
        "script", "style", "head", "title", "meta", "link", "iframe", "frame", "frameset", "object", "embed", "applet", "svg", "math",
        "template", "noscript", "textarea", "select", "button", "form", "input", "audio", "video", "canvas",
    };

    private static readonly HtmlSanitizer Sanitizer = CreateSanitizer(null);

    // Images are limited to the property's own photos (allowImage) because any other address in a mass e-mail is a way to follow who opens it.
    public static string Sanitize(string? html, Func<string, bool>? allowImage = null)
    {
        if (string.IsNullOrWhiteSpace(html)) return string.Empty;
        return (allowImage is null ? Sanitizer : CreateSanitizer(allowImage)).Sanitize(html).Trim();
    }

    private static HtmlSanitizer CreateSanitizer(Func<string, bool>? allowImage)
    {
        var sanitizer = new HtmlSanitizer(new HtmlSanitizerOptions
        {
            AllowedTags = new HashSet<string>(AllowedTags, StringComparer.OrdinalIgnoreCase),
            AllowedAttributes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "href", "src", "alt", "width", "height", "style", "align", "valign", "role", "cellpadding", "cellspacing", "border",
            },
            AllowedSchemes = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "https", "mailto" },
            UriAttributes = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "href", "src" },
            AllowedCssProperties = new HashSet<string>(AllowedCss, StringComparer.OrdinalIgnoreCase),
            AllowedAtRules = new HashSet<CssRuleType>(),
            AllowedCssClasses = new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            AllowDataAttributes = false,
        })
        {
            KeepChildNodes = true,
        };

        sanitizer.RemovingTag += (_, e) =>
        {
            if (!DropWithContent.Contains(e.Tag.LocalName)) return;
            e.Tag.Remove();
            e.Cancel = true;
        };

        sanitizer.FilterUrl += (_, e) =>
        {
            if (e.SanitizedUrl is not { } url || !Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeMailto))
                e.SanitizedUrl = null;
        };

        sanitizer.PostProcessNode += (_, e) =>
        {
            if (e.Node is IElement { LocalName: "img" } image &&
                (image.GetAttribute("src") is not { Length: > 0 } src || allowImage is not null && !allowImage(src)))
                image.Remove();
            else if (e.Node is IElement { LocalName: "a" } link)
                link.SetAttribute("target", "_blank");
        };

        return sanitizer;
    }
}

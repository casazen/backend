using System.Globalization;
using System.Net;
using System.Text;
using Casazen.Core.Marketing;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Email;
using Casazen.Infrastructure.Email.Templates;

namespace Casazen.Infrastructure.Marketing;

public static class MarketingEmailFooter
{
    private const string Font = "-apple-system,BlinkMacSystemFont,'Segoe UI',Roboto,Helvetica,Arial,sans-serif";
    private const string Muted = "#52606d";
    private const string LinkStyle = "color:" + Muted + ";text-decoration:underline;";

    private static readonly CultureInfo English = GuestLanguages.CultureOf("en");

    // The contact gave no language more often than not: the account language of the host is the language the campaign is written in.
    public static CultureInfo CultureFor(string? contactLanguage, string? orgDefaultLanguage)
    {
        var primary = contactLanguage?.Trim().Split('-', '_')[0];
        return GuestLanguages.CultureOf(GuestLanguages.Normalize(primary) ?? GuestLanguages.Normalize(orgDefaultLanguage));
    }

    public static string Html(MarketingSender sender, string unsubscribeUrl, CultureInfo culture)
    {
        ArgumentNullException.ThrowIfNull(sender);
        var lines = new List<string>();

        if (sender.Name.Length > 0)
        {
            lines.Add(sender.Brand is { } brand
                ? Text("MarketingFooter_SenderBrand", culture, sender.Name, brand)
                : Text("MarketingFooter_Sender", culture, sender.Name));
        }

        var legal = new List<string>();
        if (sender.RegisteredOffice is { } office)
            legal.Add(Encode(office));
        if (sender.VatNumber is { } vat)
            legal.Add(Text("MarketingFooter_Vat", culture, vat));
        if (legal.Count > 0)
            lines.Add(string.Join(" · ", legal));

        var contacts = new List<string>();
        if (sender.Email is { } email)
        {
            contacts.Add(GuestEmailBranding.CleanReplyTo(email) is { } address
                ? $"<a href=\"mailto:{Encode(address)}\" style=\"{LinkStyle}\">{Encode(address)}</a>"
                : Encode(email));
        }
        if (sender.Phone is { } phone)
        {
            contacts.Add(IsDialable(phone)
                ? $"<a href=\"tel:{phone}\" style=\"{LinkStyle}\">{phone}</a>"
                : Encode(phone));
        }
        if (contacts.Count > 0)
            lines.Add(string.Format(culture, EmailTexts.Get("MarketingFooter_Contact", culture), string.Join(" · ", contacts)));
        else if (sender.CanReply)
            lines.Add(EmailTexts.Get("MarketingFooter_Reply", culture));

        // The opt-out label is in the reader's language, and in English too: the language of a contact is often unknown.
        var unsubscribe = WebUtility.HtmlEncode(unsubscribeUrl);
        var optOut = $"<a href=\"{unsubscribe}\" style=\"{LinkStyle}\">{EmailTexts.Get("MarketingFooter_Unsubscribe", culture)}</a>";
        if (culture.TwoLetterISOLanguageName != "en")
            optOut += $" | <a href=\"{unsubscribe}\" style=\"{LinkStyle}\">{EmailTexts.Get("MarketingFooter_Unsubscribe", English)}</a>";
        lines.Add(optOut);

        var html = new StringBuilder();
        html.Append("<table role=\"presentation\" width=\"100%\" cellpadding=\"0\" cellspacing=\"0\" border=\"0\"><tr><td align=\"center\" style=\"padding:24px 12px;\">")
            .Append("<table role=\"presentation\" width=\"600\" cellpadding=\"0\" cellspacing=\"0\" border=\"0\" style=\"width:100%;max-width:600px;\"><tr>")
            .Append($"<td style=\"font-family:{Font};font-size:12px;line-height:1.6;color:{Muted};text-align:center;\">");
        foreach (var line in lines)
            html.Append("<p style=\"margin:0 0 6px 0;\">").Append(line).Append("</p>");
        html.Append("</td></tr></table></td></tr></table>");
        return html.ToString();
    }

    private static string Text(string key, CultureInfo culture, params string[] values) =>
        string.Format(culture, EmailTexts.Get(key, culture), values.Select(v => (object)Encode(v)).ToArray());

    private static string Encode(string value) => EmailHtmlBuilder.Encode(value);

    private static bool IsDialable(string phone) =>
        phone.Length is > 0 and <= 20 && phone.Select((c, i) => char.IsAsciiDigit(c) || (c == '+' && i == 0)).All(ok => ok);
}

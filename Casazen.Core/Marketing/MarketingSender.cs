using System.Globalization;
using System.Text;
using Casazen.Core.DTOs;
using Casazen.Core.Entities;

namespace Casazen.Core.Marketing;

// Who a promotional e-mail comes from, as its footer prints it: art. 8 D.Lgs. 70/2003 and art. 130 c.5 Codice privacy ask a commercial
// message to name its sender and to give a contact where the person can exercise the rights. Only what the host already chose to publish
// is read (the operator of the booking site, the published e-mail and phone); the account phone, the fiscal code and the fiscal issuer
// profile are never read here.
public sealed record MarketingSender(
    string Name,
    string? Brand,
    string? RegisteredOffice,
    string? VatNumber,
    string? Email,
    string? Phone,
    bool CanReply,
    bool HasLegalName)
{
    public bool HasContact => Email is not null || Phone is not null || CanReply;

    public bool IsComplete => HasLegalName && RegisteredOffice is not null && HasContact;

    public static MarketingSender FromOrg(Org org, string? replyTo)
    {
        var operatorData = PublicOperatorDto.FromOrg(org);
        var legalName = Clean(operatorData?.LegalName);
        var displayName = Clean(org.DisplayName);
        var name = legalName ?? displayName ?? Clean(org.Name) ?? string.Empty;
        var brand = legalName is not null && displayName is not null
                    && !string.Equals(displayName, legalName, StringComparison.OrdinalIgnoreCase)
            ? displayName
            : null;

        return new MarketingSender(
            name,
            brand,
            Clean(operatorData?.RegisteredOffice),
            Clean(operatorData?.VatNumber),
            Clean(PublicOrgDto.PublishedContactEmail(org)),
            Clean(org.PublicPhone),
            !string.IsNullOrWhiteSpace(replyTo),
            legalName is not null);
    }

    // A value comes from the host's settings: a right-to-left override or a line break in it could make the footer read as someone else.
    private static string? Clean(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        var builder = new StringBuilder(value.Length);
        foreach (var rune in value.EnumerateRunes())
        {
            switch (Rune.GetUnicodeCategory(rune))
            {
                case UnicodeCategory.Control:
                case UnicodeCategory.Format:
                case UnicodeCategory.LineSeparator:
                case UnicodeCategory.ParagraphSeparator:
                case UnicodeCategory.SpaceSeparator:
                    builder.Append(' ');
                    break;
                case UnicodeCategory.PrivateUse:
                case UnicodeCategory.OtherNotAssigned:
                case UnicodeCategory.Surrogate:
                    break;
                default:
                    builder.Append(rune.ToString());
                    break;
            }
        }

        var text = string.Join(' ', builder.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries));
        return text.Length == 0 ? null : text;
    }
}

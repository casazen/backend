using System.Globalization;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Portals;
using Casazen.Core.Exceptions;
using Casazen.Core.Regulatory;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Email;
using Casazen.Infrastructure.Email.Templates;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Agents.Services.Portals;

/// <summary>The letter to the office that gives the user names, written with the data of the organization. Nothing in it is written by the model.</summary>
public sealed class PortalCredentialLetter(AppDbContext db, IEmailQueue emails)
{
    // The office is Italian, whatever the language of who asks.
    private static readonly CultureInfo Italian = CultureInfo.GetCultureInfo("it");

    private const int MaxHouses = 200;

    internal async Task<(PortalCredentialRequest Request, EmailContent Content)> WriteAsync(Guid orgId, PortalCard card, IReadOnlyList<Guid>? houses, CancellationToken ct)
    {
        var letter = await LetterAsync(orgId, card, houses, ct);
        var (subject, body) = EmailTemplates.PortalRequestText(Italian, letter);
        return (new PortalCredentialRequest(card.Office.It, card.OfficeEmail, letter.ReplyTo, letter.Houses.Count, subject, body, false), EmailTemplates.PortalRequest(Italian, letter));
    }

    internal bool Send(PortalCredentialRequest request, EmailContent content) => request.To is { } to && emails.Enqueue(to, content, EmailTemplates.Names.PortalRequest);

    private async Task<PortalRequestLetter> LetterAsync(Guid orgId, PortalCard card, IReadOnlyList<Guid>? houses, CancellationToken ct)
    {
        var org = await db.Orgs.AsNoTracking().FirstAsync(org => org.Id == orgId, ct);
        if (string.IsNullOrWhiteSpace(org.ContactEmail))
            throw new DomainRuleException("portal_contact_missing", "PortalContactMissing");

        var query = db.Properties.AsNoTracking().Where(property => property.OrgId == orgId && property.IsActive);
        if (houses is not null)
            query = query.Where(property => houses.Contains(property.Id));
        else if (card.Regions.Count > 0)
            query = query.Where(property => property.RegionCode != null && card.Regions.Contains(property.RegionCode));
        var rows = await query.OrderBy(property => property.Name).Take(MaxHouses).Select(property => new { property.Name, property.City, property.CinCode }).ToListAsync(ct);

        var name = First(org.LegalName, org.DisplayName, org.Name);
        var lines = new List<(string, string)> { ("PortalRequest_Operator", name) };
        if (!string.IsNullOrWhiteSpace(org.RegisteredOffice))
            lines.Add(("PortalRequest_Office", org.RegisteredOffice));
        if (!string.IsNullOrWhiteSpace(org.ContactPhone))
            lines.Add(("PortalRequest_Phone", org.ContactPhone));
        return new PortalRequestLetter(
            card.Name.It, name, org.ContactEmail, lines,
            [.. rows.Select(row => string.Join(", ", new[] { row.Name, row.City, CinFormat.IsValid(row.CinCode) ? $"CIN {CinFormat.Normalize(row.CinCode)}" : null }.Where(part => !string.IsNullOrWhiteSpace(part))))]);
    }

    private static string First(params string?[] names) => names.First(name => !string.IsNullOrWhiteSpace(name))!;
}

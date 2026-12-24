using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Enums;
using Casazen.Core.Platform;
using Casazen.Core.Regulatory;
using Casazen.Core.Services;
using Casazen.Core.TouristTax;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Services;

public sealed class PropertyObligationsService(
    AppDbContext db,
    IComplianceStatusService status,
    ITicinoNotificationService ticino,
    ISwissNotificationService swiss,
    TimeProvider clock,
    OutsideDelivery? delivery = null) : IPropertyObligationsService
{
    private static readonly string[] Broken =
    [
        ComplianceReasonCodes.AlloggiatiFailed, ComplianceReasonCodes.AlloggiatiIncomplete, ComplianceReasonCodes.CredentialsRefused,
        ComplianceReasonCodes.ConnectionInactive, ComplianceReasonCodes.DeadlineOverdue,
    ];

    public async Task<IReadOnlyList<PropertyObligations>> GetAsync(HostScope scope, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(scope);
        var properties = await db.Properties.AsNoTracking()
            .Where(PropertyRentalModeRules.IsShortRent)
            .Where(p => p.OrgId == scope.OrgId)
            .InScope(scope)
            .OrderBy(p => p.Name)
            .Select(p => new { p.Id, p.Name, p.ShortCode, p.City, p.Country, p.CinCode })
            .ToListAsync(ct);
        if (properties.Count == 0)
            return [];

        var ids = properties.Select(p => p.Id).ToList();
        var today = clock.TodayInRomeAsDateOnly();
        var itemsOf = (await status.EvaluateAsync(scope, ct)).Items.ToLookup(i => i.PropertyId);
        var ticinoDays = (await ticino.ListPendingDaysAsync(scope.OrgId, ids, today, ct)).ToLookup(d => d.PropertyId, d => (DateTime?)d.DueAtUtc);
        var swissDays = (await swiss.ListPendingDaysAsync(scope.OrgId, ids, today, ct)).ToLookup(d => d.PropertyId, d => d.DueAtUtc);
        var istatRefused = await IstatCredentialsRefusedAsync(scope.OrgId, ids, ct);
        var policeIsReal = (delivery ?? OutsideDelivery.Default).Real;

        var rows = new List<PropertyObligations>();
        foreach (var property in properties)
        {
            if (!TouristTaxComune.IsItalianCountry(property.Country))
            {
                var inTicino = await ticino.IsPropertyInTicinoAsync(property.Id);
                rows.Add(new PropertyObligations(
                    property.Id, property.Name, property.ShortCode, property.City, inTicino ? ObligationArea.Ticino : ObligationArea.Switzerland,
                    Days((inTicino ? ticinoDays : swissDays)[property.Id].ToList()),
                    new(ObligationState.NotRequired), new(ObligationState.NotRequired), null, null));
                continue;
            }

            var items = itemsOf[property.Id].ToList();
            var istat = StatusOf(items, ComplianceItemKind.Istat);
            rows.Add(new PropertyObligations(
                property.Id, property.Name, property.ShortCode, property.City, ObligationArea.Italy,
                policeIsReal
                    ? StatusOf(items, ComplianceItemKind.Alloggiati, ComplianceItemKind.Connection, ComplianceItemKind.Credentials)
                    : new(ObligationState.NotActive),
                istatRefused.Contains(property.Id)
                    ? istat with { State = ObligationState.Problem, Reason = ComplianceReasonCodes.CredentialsRefused }
                    : istat,
                StatusOf(items, ComplianceItemKind.TouristTax, ComplianceItemKind.MunicipalityRate),
                CinFormat.Normalize(property.CinCode),
                CinFormat.GetStatus(property.CinCode)));
        }

        return rows;
    }

    internal static ObligationStatus StatusOf(IEnumerable<ComplianceStatusItem> items, params ComplianceItemKind[] kinds)
    {
        var ofKinds = items.Where(i => kinds.Contains(i.Kind)).ToList();
        if (ofKinds.Count == 0)
            return new(ObligationState.NothingDue);

        var waiting = ofKinds.Where(i => i.Verdict.NeedsAttention)
            .OrderByDescending(i => Broken.Contains(i.Verdict.Reason))
            .ThenBy(i => i.DueAt ?? DateTime.MaxValue)
            .ToList();
        if (waiting.Count == 0)
            return new(ofKinds.All(i => i.Verdict.Light == ComplianceLight.Green) ? ObligationState.Compliant : ObligationState.InProgress);

        var worst = waiting[0];
        return new(
            Broken.Contains(worst.Verdict.Reason) ? ObligationState.Problem : ObligationState.ToDo,
            waiting.Count,
            worst.Verdict.Reason,
            waiting.Select(i => i.Period).Where(p => p is not null).Order(StringComparer.Ordinal).FirstOrDefault(),
            waiting.Min(i => i.DueAt));
    }

    private ObligationStatus Days(IReadOnlyList<DateTime?> dueDays)
    {
        if (dueDays.Count == 0)
            return new(ObligationState.NothingDue);

        var due = dueDays.Min();
        var overdue = due < clock.GetUtcNow().UtcDateTime;
        return new(overdue ? ObligationState.Problem : ObligationState.ToDo, dueDays.Count, overdue ? ComplianceReasonCodes.DeadlineOverdue : null, null, due);
    }

    /// <summary>The Region refused the credentials on the last day tried: whatever was accepted later clears it.</summary>
    private async Task<IReadOnlySet<Guid>> IstatCredentialsRefusedAsync(Guid orgId, IReadOnlyList<Guid> propertyIds, CancellationToken ct)
    {
        if (!db.Database.IsNpgsql())
            return new HashSet<Guid>();

        var ids = propertyIds.ToArray();
        var refused = await db.Database.SqlQuery<Guid>($"""
            SELECT last."PropertyId" AS "Value" FROM (
                SELECT DISTINCT ON ("PropertyId") "PropertyId", "State", "UpdatedAt" FROM "Ross1000Days"
                WHERE "OrgId" = {orgId} AND "PropertyId" = ANY({ids}) ORDER BY "PropertyId", "UpdatedAt" DESC
            ) last
            LEFT JOIN "PropertyIstatCredentials" c ON c."PropertyId" = last."PropertyId"
            WHERE last."State" = 'credentials_rejected' AND (c."UpdatedAt" IS NULL OR c."UpdatedAt" <= last."UpdatedAt")
            """).ToListAsync(ct);
        return refused.ToHashSet();
    }
}

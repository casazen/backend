using Casazen.Core.Authorization;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Services;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.Services;

/// <inheritdoc cref="IOwnerDirectoryService"/>
/// <remarks>
/// <list type="bullet">
/// <item><b>One statement.</b> The owners and, for each, the number of its properties, the kind and the currency of its fiscal profile and the mandate in force are one
/// projected query: correlated scalar sub-queries, never a read for each owner and never an entity with its encrypted identifiers (only the columns of the list are read).
/// The profile in force is the one that covers today, else the newest (the rule of the page of the owner); the mandate in force is the owner's own (no ownership) that
/// covers today, the latest start when more do: <see cref="OwnerMandateRules.InForce"/> says it in memory and a test keeps the two in step.</item>
/// <item><b>Reach.</b> See <see cref="IOwnerDirectoryService"/>: a partial scope keeps only the owners with at least one period, every period on a property it reaches
/// (<c>InScope</c> on the properties, the one way a list applies the reach), exactly what <see cref="IOwnerMandateService"/> lets the caller open.</item>
/// <item><b>Logs</b> carry the org, the reach and the count: never a name, an address or an IBAN.</item>
/// </list>
/// </remarks>
public sealed class OwnerDirectoryService(AppDbContext db, TimeProvider time, ILogger<OwnerDirectoryService> logger) : IOwnerDirectoryService
{
    public async Task<IReadOnlyList<OwnerDirectoryRow>> ListAsync(HostScope scope, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(scope);

        var orgId = scope.OrgId;
        var today = time.TodayInRomeAsDateOnly();

        var startOfToday = RomeCalendar.StartOfDayUtc(today);
        var existing = db.Properties.Where(p => p.OrgId == orgId).Select(p => p.Id);

        var owners = db.PropertyOwners.AsNoTracking().Where(o => o.OrgId == orgId);
        if (!scope.IsOrgWide)
        {
            var reachable = db.Properties.Where(p => p.OrgId == orgId).InScope(scope).Select(p => p.Id);
            owners = owners.Where(o =>
                db.PropertyOwnerships.Any(po => po.OrgId == orgId && po.PropertyOwnerId == o.Id)
                && !db.PropertyOwnerships.Any(po => po.OrgId == orgId && po.PropertyOwnerId == o.Id && !reachable.Contains(po.PropertyId)));
        }

        var rows = await owners
            .OrderBy(o => o.LastName)
            .ThenBy(o => o.FirstName)
            .ThenBy(o => o.Id)
            .Select(o => new
            {
                o.Id,
                o.FirstName,
                o.LastName,
                o.Email,
                o.Phone,
                o.TaxRegime,
                o.Iban,
                o.CreatedAt,
                PropertyCount = db.PropertyOwnerships
                    .Where(po => po.OrgId == orgId && po.PropertyOwnerId == o.Id && (po.OwnershipEnd == null || po.OwnershipEnd >= startOfToday) && existing.Contains(po.PropertyId))
                    .Select(po => po.PropertyId)
                    .Distinct()
                    .Count(),

                EntityKind = db.OwnerFiscalProfiles
                    .Where(p => p.OrgId == orgId && p.PropertyOwnerId == o.Id)
                    .OrderByDescending(p => p.ValidFrom <= today && (p.ValidTo == null || p.ValidTo >= today))
                    .ThenByDescending(p => p.ValidFrom)
                    .Select(p => (OwnerEntityKind?)p.EntityKind)
                    .FirstOrDefault(),
                SettlementCurrency = db.OwnerFiscalProfiles
                    .Where(p => p.OrgId == orgId && p.PropertyOwnerId == o.Id)
                    .OrderByDescending(p => p.ValidFrom <= today && (p.ValidTo == null || p.ValidTo >= today))
                    .ThenByDescending(p => p.ValidFrom)
                    .Select(p => p.SettlementCurrency)
                    .FirstOrDefault(),

                MandateId = db.OwnerMandates
                    .Where(m => m.OrgId == orgId && m.PropertyOwnerId == o.Id && m.PropertyOwnershipId == null && m.ValidFrom <= today && (m.ValidTo == null || m.ValidTo >= today))
                    .OrderByDescending(m => m.ValidFrom)
                    .Select(m => (Guid?)m.Id)
                    .FirstOrDefault(),
                MandateFrom = db.OwnerMandates
                    .Where(m => m.OrgId == orgId && m.PropertyOwnerId == o.Id && m.PropertyOwnershipId == null && m.ValidFrom <= today && (m.ValidTo == null || m.ValidTo >= today))
                    .OrderByDescending(m => m.ValidFrom)
                    .Select(m => (DateOnly?)m.ValidFrom)
                    .FirstOrDefault(),
                MandateTo = db.OwnerMandates
                    .Where(m => m.OrgId == orgId && m.PropertyOwnerId == o.Id && m.PropertyOwnershipId == null && m.ValidFrom <= today && (m.ValidTo == null || m.ValidTo >= today))
                    .OrderByDescending(m => m.ValidFrom)
                    .Select(m => m.ValidTo)
                    .FirstOrDefault(),
                MandatePercent = db.OwnerMandates
                    .Where(m => m.OrgId == orgId && m.PropertyOwnerId == o.Id && m.PropertyOwnershipId == null && m.ValidFrom <= today && (m.ValidTo == null || m.ValidTo >= today))
                    .OrderByDescending(m => m.ValidFrom)
                    .Select(m => (decimal?)m.CommissionPercent)
                    .FirstOrDefault(),
                MandateBase = db.OwnerMandates
                    .Where(m => m.OrgId == orgId && m.PropertyOwnerId == o.Id && m.PropertyOwnershipId == null && m.ValidFrom <= today && (m.ValidTo == null || m.ValidTo >= today))
                    .OrderByDescending(m => m.ValidFrom)
                    .Select(m => (CommissionBase?)m.CommissionBase)
                    .FirstOrDefault(),
                MandateIncludesVat = db.OwnerMandates
                    .Where(m => m.OrgId == orgId && m.PropertyOwnerId == o.Id && m.PropertyOwnershipId == null && m.ValidFrom <= today && (m.ValidTo == null || m.ValidTo >= today))
                    .OrderByDescending(m => m.ValidFrom)
                    .Select(m => (bool?)m.CommissionIncludesVat)
                    .FirstOrDefault(),
            })
            .ToListAsync(ct);

        var shares = await SharesAsync(orgId, rows.Select(r => r.Id).ToList(), startOfToday, ct);

        logger.LogInformation("Owner list of org {OrgId} read: {Count} owners, {Reach}", orgId, rows.Count, scope.IsOrgWide ? "whole org" : "partial reach");
        return
        [
            .. rows.Select(r => new OwnerDirectoryRow(
                r.Id,
                r.FirstName,
                r.LastName,
                r.Email,
                r.Phone,
                r.TaxRegime,
                r.Iban,
                r.CreatedAt,
                r.PropertyCount,
                r.EntityKind,
                r.SettlementCurrency,
                r.MandateId is { } mandateId && r.MandateFrom is { } validFrom && r.MandatePercent is { } percent && r.MandateBase is { } commissionBase && r.MandateIncludesVat is { } includesVat
                    ? new OwnerDirectoryMandate(mandateId, validFrom, r.MandateTo, percent, commissionBase, includesVat)
                    : null)
            {
                Shares = shares.GetValueOrDefault(r.Id) ?? [],
            }),
        ];
    }

    // One statement for the whole list. An owner may hold the same property in more periods (a share that changes): the list shows the
    // period in force today, else the next one, the same «not ended» periods PropertyCount counts.
    private async Task<Dictionary<Guid, IReadOnlyList<OwnerDirectoryShare>>> SharesAsync(
        Guid orgId, IReadOnlyCollection<Guid> ownerIds, DateTime startOfToday, CancellationToken ct)
    {
        if (ownerIds.Count == 0)
            return [];

        var periods = await db.PropertyOwnerships.AsNoTracking()
            .Where(po => po.OrgId == orgId && ownerIds.Contains(po.PropertyOwnerId) && (po.OwnershipEnd == null || po.OwnershipEnd >= startOfToday))
            .Join(db.Properties.Where(p => p.OrgId == orgId), po => po.PropertyId, p => p.Id,
                (po, p) => new { po.PropertyOwnerId, po.PropertyId, p.ShortCode, p.Name, po.SharePercent, po.OwnershipStart })
            .ToListAsync(ct);

        return periods
            .GroupBy(p => p.PropertyOwnerId)
            .ToDictionary(
                owner => owner.Key,
                owner => (IReadOnlyList<OwnerDirectoryShare>)owner
                    .GroupBy(p => p.PropertyId)
                    .Select(property => property
                        .OrderBy(p => p.OwnershipStart <= startOfToday ? 0 : 1)
                        .ThenByDescending(p => p.OwnershipStart <= startOfToday ? p.OwnershipStart : DateTime.MinValue)
                        .ThenBy(p => p.OwnershipStart)
                        .First())
                    .OrderBy(p => p.ShortCode ?? p.Name, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(p => p.PropertyId)
                    .Select(p => new OwnerDirectoryShare(p.PropertyId, p.ShortCode, p.Name, p.SharePercent))
                    .ToList());
    }
}

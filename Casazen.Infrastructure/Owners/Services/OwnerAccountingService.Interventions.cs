using System.Globalization;
using Casazen.Core.Documents;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.ServiceRequests.Enums;
using Casazen.Core.Services;
using Casazen.Core.Suppliers;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Email.Templates;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Services;

public sealed partial class OwnerAccountingService
{
    internal const string InterventionTextKey = "OwnerLedger_InterventionExpense";

    internal const string InterventionKeyPrefix = "intervention:";

    private const string DefaultTimezone = "Europe/Rome";

    private async Task<IReadOnlyList<OwnerPaidIntervention>> ReadOwnerPaidInterventionsAsync(Guid orgId, Period period, Guid? propertyId, CancellationToken ct)
    {
        // The day of the work is decided in the property's time zone, so the UTC window is one day wider on each side and narrowed below.
        var fromUtc = period.StartUtc.AddDays(-1);
        var untilUtc = period.EndUtc.AddDays(1);
        var rows = await db.ServiceRequests.AsNoTracking()
            .OnlyVisibleToHost()
            .Where(r => r.OrgId == orgId
                        && r.Payer == ServiceRequestPayer.Owner
                        && r.RentalContext != ServiceRequestRentalContext.Showcase
                        && r.PropertyId != null
                        && (propertyId == null || r.PropertyId == propertyId)
                        && r.Category != ServiceCategories.Cleaning
                        && (r.Status == ServiceRequestStatus.Completato || r.Status == ServiceRequestStatus.Pagato)
                        && !(r.Status == ServiceRequestStatus.Completato && r.FinalAmountNeedsConfirmation && r.FinalAmountConfirmedAt == null)
                        && (r.ScheduledStartUtc ?? r.CompletedAt ?? r.PaidAt) >= fromUtc
                        && (r.ScheduledStartUtc ?? r.CompletedAt ?? r.PaidAt) < untilUtc)
            .Select(r => new
            {
                r.Id,
                PropertyId = r.PropertyId!.Value,
                r.Category,
                At = (r.ScheduledStartUtc ?? r.CompletedAt ?? r.PaidAt)!.Value,
                r.FinalAmountCents,
                r.QuotedAmountCents,
                r.Currency,
            })
            .ToListAsync(ct);
        if (rows.Count == 0)
            return [];

        var properties = rows.Select(r => r.PropertyId).Distinct().ToList();
        var timezones = await db.Properties
            .IgnoreQueryFilters([AppDbContext.SoftDeleteQueryFilter])
            .AsNoTracking()
            .Where(p => p.OrgId == orgId && properties.Contains(p.Id))
            .Select(p => new { p.Id, p.Timezone })
            .ToDictionaryAsync(p => p.Id, p => p.Timezone, ct);

        var found = new List<OwnerPaidIntervention>();
        foreach (var row in rows)
        {
            var day = WorkDay(row.At, timezones.GetValueOrDefault(row.PropertyId));
            if (!period.Contains(day))
                continue;

            // Only a price the supplier stated or committed to: an estimate is never a cost of the owner.
            var cents = row.FinalAmountCents ?? row.QuotedAmountCents;
            found.Add(new OwnerPaidIntervention(row.Id, row.PropertyId, row.Category, day, cents, StayCurrency.Normalize(row.Currency)));
        }

        return found;
    }

    private static DateOnly WorkDay(DateTime atUtc, string? timezone)
    {
        var utc = DateTime.SpecifyKind(atUtc, DateTimeKind.Utc);
        var zone = timezone is { Length: > 0 } && TimezoneHelper.IsValidTimezone(timezone) ? timezone : DefaultTimezone;
        return DateOnly.FromDateTime(TimezoneHelper.ConvertUtcToLocal(utc, zone));
    }

    private async Task PlanInterventionsAsync(PlanInputs inputs, IReadOnlyList<OwnerPaidIntervention> interventions, CancellationToken ct)
    {
        if (interventions.Count == 0)
            return;

        var plan = inputs.Plan;
        CultureInfo? culture = null;
        foreach (var intervention in interventions)
        {
            if (SharesOn(plan, inputs.Ownerships, intervention.PropertyId, intervention.WorkDay, intervention.Id) is not { } shares)
                continue;

            // The payer is locked once the work is done, so an intervention without a price would otherwise hold the statement back for good.
            if (intervention.AmountCents is not > 0)
            {
                foreach (var share in shares)
                    plan.Issues.Add(new OwnerReadinessIssue(OwnerReadinessCodes.SourceAmountMissing, share.OwnerId, intervention.PropertyId, intervention.Id, Blocking: false));
                continue;
            }

            culture ??= await OrgCultureAsync(inputs.OrgId, ct);
            var total = intervention.AmountCents.Value / 100m;
            var description = string.Format(
                culture,
                EmailTexts.Get(InterventionTextKey, culture),
                EmailTemplates.ServiceCategoryLabel(culture, intervention.Category),
                DocumentLanguages.Day(intervention.WorkDay));
            var split = Split(total, shares);
            for (var i = 0; i < shares.Count; i++)
            {
                var share = shares[i];
                var mandate = OwnerMandateRules.InForce(inputs.Mandates, share.OwnerId, share.OwnershipId, intervention.WorkDay);
                if (mandate is null)
                {
                    plan.MandateMissing(share.OwnerId, intervention.PropertyId, intervention.Id);
                    continue;
                }

                var context = await ContextAsync(inputs.OrgId, share.OwnerId, inputs.Period, plan, inputs.Contexts, ct);
                var source = new Source(
                    OwnerLedgerEntryType.OwnerExpense,
                    OwnerLedgerSourceType.InterventionRequest,
                    intervention.Id,
                    OwnerLedgerCleaningRecharges.ReferenceOf(intervention.Id),
                    InterventionKeyPrefix + intervention.Id.ToString("N"),
                    intervention.PropertyId,
                    intervention.Currency,
                    -total,
                    intervention.WorkDay,
                    intervention.WorkDay,
                    null,
                    intervention.WorkDay,
                    description);
                inputs.Builder.Add(WithMandate(source, mandate), share, -split[i], context);
            }
        }
    }

    private sealed record OwnerPaidIntervention(Guid Id, Guid PropertyId, string Category, DateOnly WorkDay, int? AmountCents, string Currency);
}

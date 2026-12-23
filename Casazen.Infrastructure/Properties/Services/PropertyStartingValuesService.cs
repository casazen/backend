using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.OrgTeam;
using Casazen.Core.Properties.Contracts;
using Casazen.Core.Properties.Entities;
using Casazen.Core.Properties.Services;
using Casazen.Core.Services;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Properties.Services;

public sealed class PropertyStartingValuesService(AppDbContext db, TimeProvider timeProvider, IActivityLog activityLog) : IPropertyStartingValuesService
{
    public async Task<PropertyStartingValues> GetAsync(Guid orgId, CancellationToken ct = default)
    {
        var late = await db.Orgs.AsNoTracking().Where(o => o.Id == orgId).Select(o => o.DefaultLateArrivalUntil).FirstOrDefaultAsync(ct);
        var stored = await db.OrgPropertyDefaults.AsNoTracking().FirstOrDefaultAsync(d => d.OrgId == orgId, ct);
        return View(stored, late);
    }

    public Task<PropertyStartingValues> SaveSheetAsync(Guid orgId, PropertyStartingSheet sheet, string? actorUserId, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sheet);
        var checkIn = PropertyHouseRules.ToWholeMinutes(sheet.CheckInFrom);
        var late = PropertyGeneralDetails.ToWholeMinutes(sheet.LateArrivalUntil);
        PropertyGeneralDetails.EnsureLateArrival(checkIn, late);
        return SaveAsync(orgId, actorUserId, async (defaults, org, now) =>
        {
            if (sheet.CancellationPolicyId is { } policyId && !await db.CancellationPolicies.AnyAsync(p => p.Id == policyId, ct))
                throw new DomainRuleException(PropertyService.CancellationPolicyNotFoundCode, "PropertyCancellationPolicyNotFound");
            defaults.CheckInFrom = checkIn;
            defaults.CheckOutBy = PropertyHouseRules.ToWholeMinutes(sheet.CheckOutBy);
            defaults.DamageDeposit = PropertyStartingValueRules.ToCents(sheet.DamageDeposit);
            defaults.CleaningFee = PropertyStartingValueRules.ToCents(sheet.CleaningFee);
            defaults.CancellationPolicyId = sheet.CancellationPolicyId;
            org.DefaultLateArrivalUntil = late;
            org.UpdatedAt = now;
            org.SettingsUpdatedAt = now;
            org.SettingsUpdatedByUserId = actorUserId;
        }, ct);
    }

    public Task<PropertyStartingValues> SavePricingAsync(Guid orgId, PropertyStartingPricing pricing, string? actorUserId, CancellationToken ct = default)
    {
        PropertyStartingValueRules.EnsurePricing(pricing);
        return SaveAsync(orgId, actorUserId, (defaults, _, _) =>
        {
            defaults.MinNights = pricing.MinNights;
            defaults.WeekendSurchargePercent = PropertyStartingValueRules.ToCents(pricing.WeekendSurchargePercent);
            defaults.WeeklyDiscountPercent = PropertyStartingValueRules.ToCents(pricing.WeeklyDiscountPercent);
            defaults.MonthlyDiscountPercent = PropertyStartingValueRules.ToCents(pricing.MonthlyDiscountPercent);
            defaults.PetFee = PropertyStartingValueRules.ToCents(pricing.PetFee);
            defaults.ExtraGuestFeePerNight = PropertyStartingValueRules.ToCents(pricing.ExtraGuestFeePerNight);
            return Task.CompletedTask;
        }, ct);
    }

    public async Task<IReadOnlyList<StayDiscountTier>> ApplyToNewAsync(Property property, PropertyCreationInput input, CancellationToken ct = default) =>
        PropertyStartingValueRules.Apply(property, input, await GetAsync(property.OrgId, ct));

    private async Task<PropertyStartingValues> SaveAsync(
        Guid orgId, string? actorUserId, Func<OrgPropertyDefaults, Org, DateTime, Task> change, CancellationToken ct)
    {
        // The two pages write halves of the same row: the first save of each, made together, would otherwise insert it twice.
        await using var transaction = await PostgresAdvisoryLocks.BeginLockedTransactionAsync(
            db, ct, (PostgresAdvisoryLocks.Scope.OrgPropertyDefaults, orgId.ToString("N")));
        var org = await db.Orgs.FirstOrDefaultAsync(o => o.Id == orgId, ct)
            ?? throw new NotFoundException($"Organization {orgId} not found") { MessageKey = "OrganizationNotFound" };
        var defaults = await db.OrgPropertyDefaults.FirstOrDefaultAsync(d => d.OrgId == orgId, ct);
        if (defaults is null)
        {
            defaults = new OrgPropertyDefaults { OrgId = orgId };
            db.OrgPropertyDefaults.Add(defaults);
        }

        var now = UtcDateTime.TruncateToMicroseconds(timeProvider.GetUtcNow().UtcDateTime);
        await change(defaults, org, now);
        defaults.UpdatedAt = now;
        defaults.UpdatedByUserId = actorUserId;
        activityLog.Record(OrgActivity.Of(orgId, OrgActivityType.OrgSettingsChanged, actorUserId, orgId.ToString()));
        await db.SaveChangesAsync(ct);
        if (transaction is not null)
            await transaction.CommitAsync(ct);
        return View(defaults, org.DefaultLateArrivalUntil);
    }

    private static PropertyStartingValues View(OrgPropertyDefaults? stored, TimeOnly? late) =>
        stored is null
            ? new PropertyStartingValues { LateArrivalUntil = late }
            : new PropertyStartingValues
            {
                CheckInFrom = stored.CheckInFrom,
                CheckOutBy = stored.CheckOutBy,
                LateArrivalUntil = late,
                DamageDeposit = stored.DamageDeposit,
                CleaningFee = stored.CleaningFee,
                CancellationPolicyId = stored.CancellationPolicyId,
                MinNights = stored.MinNights,
                WeekendSurchargePercent = stored.WeekendSurchargePercent,
                WeeklyDiscountPercent = stored.WeeklyDiscountPercent,
                MonthlyDiscountPercent = stored.MonthlyDiscountPercent,
                PetFee = stored.PetFee,
                ExtraGuestFeePerNight = stored.ExtraGuestFeePerNight,
                UpdatedAt = stored.UpdatedAt,
                UpdatedByUserId = stored.UpdatedByUserId,
            };
}

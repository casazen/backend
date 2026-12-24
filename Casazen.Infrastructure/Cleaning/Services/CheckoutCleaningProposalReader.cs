using Casazen.Core.Cleaning.Contracts;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Entities;
using Casazen.Core.Enums;
using Casazen.Core.Regulatory;
using Casazen.Core.Services;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Cleaning.Services;

internal static class CheckoutCleaningProposalReader
{
    public static async Task<CheckoutCleaningProposal?> ReadAsync(
        AppDbContext db, IServiceRequestService serviceRequests, Booking booking, DateTime nowUtc, CancellationToken ct)
    {
        var orgId = booking.OrgId;
        var setup = await BookingCleaningReader.ActiveSetupAsync(db, orgId, booking.PropertyId, ct);
        if (setup is not { CleanerKind: PropertyCleanerKind.Supplier, SupplierOrgId: { } supplierOrgId })
            return null;

        var name = await db.SupplierProfiles.AsNoTracking()
            .Where(sp => sp.OrgId == supplierOrgId && sp.Status == SupplierStatus.Active)
            .Select(sp => sp.LegalName)
            .FirstOrDefaultAsync(ct);
        if (name is null || await CleaningAutomationService.ReadStayAsync(db, orgId, booking.Id, ct) is not { } stay)
            return null;

        var duration = CleaningSchedule.DurationOf(setup.DurationMinutes);
        var planned = await CleaningAutomationService.StartForAsync(db, orgId, stay, setup, ct);
        IReadOnlyList<DateTime> starts = CleaningSchedule.HasPassed(planned, nowUtc)
            ? CleaningSchedule.StartsLeftToday(nowUtc, duration, await NextArrivalAsync(db, orgId, stay, ct), stay.Timezone).ToList()
            : [planned];
        var start = starts.Count == 0 ? null : await serviceRequests.FirstFreeStartAsync(supplierOrgId, starts, duration, ct);

        return new CheckoutCleaningProposal(
            supplierOrgId,
            name,
            start,
            duration,
            setup.PriceCents,
            StayCurrency.Normalize(stay.Currency),
            await IsChargedToOwnerAsync(db, orgId, stay, ct));
    }

    private static async Task<DateTime?> NextArrivalAsync(AppDbContext db, Guid orgId, CleaningAutomationService.StayFacts stay, CancellationToken ct)
    {
        var checkOutDay = stay.CheckOutDate.Date;
        var next = await db.Bookings.AsNoTracking()
            .Where(b => b.OrgId == orgId && b.PropertyId == stay.PropertyId && b.Id != stay.BookingId && b.NoShowAt == null
                && AlloggiatiStatusRules.ActiveBookingStatuses.Contains(b.Status) && b.CheckInDate >= checkOutDay)
            .OrderBy(b => b.CheckInDate)
            .Select(b => new { b.CheckInDate, b.Property.CheckInFrom })
            .FirstOrDefaultAsync(ct);
        return next is null
            ? null
            : RomeCalendar.ToUtc(DateOnly.FromDateTime(next.CheckInDate), next.CheckInFrom ?? BookingFlowRules.FallbackCheckInTime, RomeCalendar.ZoneOf(stay.Timezone));
    }

    // The rule of the owner statements: the real cost of a supplier's cleaning goes to the owner only under a mandate that asks for it.
    private static async Task<bool> IsChargedToOwnerAsync(AppDbContext db, Guid orgId, CleaningAutomationService.StayFacts stay, CancellationToken ct)
    {
        var day = DateOnly.FromDateTime(stay.CheckOutDate);
        var ownerships = (await db.PropertyOwnerships.AsNoTracking()
                .Where(o => o.OrgId == orgId && o.PropertyId == stay.PropertyId)
                .ToListAsync(ct))
            .Where(o => OwnershipCalendar.Covers(o.OwnershipStart, o.OwnershipEnd, day))
            .ToList();
        if (ownerships.Count == 0)
            return false;

        var owners = ownerships.Select(o => o.PropertyOwnerId).ToList();
        var mandates = await db.OwnerMandates.AsNoTracking()
            .Where(m => m.OrgId == orgId && owners.Contains(m.PropertyOwnerId))
            .ToListAsync(ct);
        return ownerships.Any(o => OwnerMandateRules.InForce(mandates, o.PropertyOwnerId, o.Id, day) is { } mandate
            && OwnerMandateRules.CleaningRechargeModeOf(mandate) == CleaningRechargeMode.ActualCost);
    }
}

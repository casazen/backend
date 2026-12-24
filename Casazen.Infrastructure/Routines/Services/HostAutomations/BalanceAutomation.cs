using Casazen.Core.Entities;
using Casazen.Core.Exceptions;
using Casazen.Core.Routines.Contracts;
using Casazen.Core.Routines.Entities;
using Casazen.Core.Routines.Enums;
using Casazen.Core.Routines.Services;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Routines.Services.HostAutomations;

public sealed class BalanceAutomation(AppDbContext db, IBookingPaymentLinkService links, TimeProvider clock) : IHostAutomationWork
{
    public HostAutomationKind Kind => HostAutomationKind.Balances;

    public bool OnlyInWritingHours => true;

    public async Task<IReadOnlyList<AutomationSubject>> DueAsync(HostAutomation settings, CancellationToken ct)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var stays = await StayAutomationReader.Upcoming(db, settings, now).Where(b => b.Source == BookingSource.Direct).ToListAsync(ct);
        return stays.Where(b => StayAutomationReader.IsDue(b, settings, now)).Select(b => StayAutomationReader.SubjectOf(b, "balance")).ToList();
    }

    public async Task<AutomationSubject?> SubjectAsync(Guid orgId, Guid subjectId, CancellationToken ct)
    {
        var booking = await db.Bookings.AsNoTracking().Include(b => b.Property).FirstOrDefaultAsync(b => b.Id == subjectId && b.OrgId == orgId, ct);
        return booking is null ? null : StayAutomationReader.SubjectOf(booking, "balance");
    }

    public async Task<AutomationCheck> CheckAsync(HostAutomation settings, AutomationSubject subject, CancellationToken ct)
    {
        var booking = await db.Bookings.AsNoTracking()
            .Include(b => b.Guest).Include(b => b.Org).Include(b => b.Payments)
            .FirstAsync(b => b.Id == subject.Id && b.OrgId == settings.OrgId, ct);
        if (booking.Source != BookingSource.Direct || booking.Status is not (BookingStatus.Confirmed or BookingStatus.CheckedIn)
            || booking.NoShowAt is not null || await IsImportedAsync(booking, ct))
            return new AutomationCheck(false, HostAutomationCodes.NotApplicable);
        if (HostPaymentLinks.BalanceOf(booking, booking.Payments) <= 0m)
            return new AutomationCheck(false, HostAutomationCodes.AlreadyPaid);
        if (ChargedAtDeadline(booking) || booking.Payments.Any(p => p.Status == PaymentStatus.Processing))
            return new AutomationCheck(false, HostAutomationCodes.ChargedAutomatically);
        if (!booking.Org.CanTakeDirectPayments)
            return new AutomationCheck(false, HostAutomationCodes.PaymentsNotConnected);
        return string.IsNullOrWhiteSpace(booking.Guest?.Email)
            ? new AutomationCheck(false, HostAutomationCodes.NoEmail)
            : new AutomationCheck(true, HostAutomationCodes.WouldSend);
    }

    // The amount and the link are made when the message leaves: a text kept from yesterday could ask for money already paid.
    public Task<AutomationResult> PrepareAsync(HostAutomation settings, AutomationSubject subject, CancellationToken ct) =>
        Task.FromResult(new AutomationResult(HostAutomationOutcome.Prepared, HostAutomationCodes.Prepared, Recommended: true));

    public async Task<AutomationResult> ActAsync(HostAutomation settings, AutomationSubject subject, CancellationToken ct)
    {
        try
        {
            var link = await links.CreateAsync(subject.Id, new BookingPaymentLinkOptions(null, null, Reminder: true), ct);
            return link.EmailQueued
                ? new AutomationResult(HostAutomationOutcome.Sent, HostAutomationCodes.Sent)
                : new AutomationResult(HostAutomationOutcome.Failed, HostAutomationCodes.SendFailed);
        }
        catch (DomainTooManyRequestsException)
        {
            return new AutomationResult(HostAutomationOutcome.Skipped, HostAutomationCodes.AskedRecently, Retry: true, Tried: false);
        }
        catch (DomainException)
        {
            return new AutomationResult(HostAutomationOutcome.Failed, HostAutomationCodes.PaymentUnavailable, Retry: true);
        }
    }

    public async Task<IReadOnlyList<HostAutomationCase>> PastCasesAsync(HostAutomation settings, CancellationToken ct)
    {
        var stays = await StayAutomationReader.Past(db, settings, clock.GetUtcNow().UtcDateTime)
            .Where(b => b.Source == BookingSource.Direct
                && (b.OctorateReservationId == null || b.OctorateReservationId == "" || db.OctorateBookingSyncs.Any(s => s.BookingId == b.Id && s.OrgId == b.OrgId)))
            .Include(b => b.Payments)
            .OrderByDescending(b => b.CheckInDate).ThenBy(b => b.Id)
            .Take(StayAutomationReader.PastCases)
            .ToListAsync(ct);
        return stays.Select(booking =>
        {
            var at = StayAutomationReader.WouldActAt(booking, settings);
            var known = booking.Payments.Where(p => (p.ProcessedAt ?? p.CreatedAt) <= at);
            var balance = HostPaymentLinks.BalanceOf(booking, known);
            var code = balance <= 0m ? HostAutomationCodes.AlreadyPaid
                : DeferredCharges.ChargesAtDeadline(booking.PaymentOption) ? HostAutomationCodes.ChargedAutomatically
                : string.IsNullOrWhiteSpace(booking.Guest?.Email) ? HostAutomationCodes.NoEmail
                : HostAutomationCodes.WouldSend;
            var would = code == HostAutomationCodes.WouldSend;
            return new HostAutomationCase(
                booking.Id, StayAutomationReader.GuestName(booking), booking.Property.Name,
                StayAutomationReader.ArrivalOf(booking), DateOnly.FromDateTime(booking.CheckOutDate), would,
                would ? HostAutomationRules.LocalDay(DateTime.SpecifyKind(at, DateTimeKind.Utc), booking.Property.Timezone) : null, code,
                would ? balance : null, would ? StayCurrency.ForProperty(booking.Property) : null);
        }).ToList();
    }

    private static bool ChargedAtDeadline(Booking booking) =>
        DeferredCharges.ChargesAtDeadline(booking.PaymentOption)
        && (DeferredCharges.FindPayment(booking, booking.Payments) is not { } deferred || !DeferredCharges.IsCollected(deferred.Status));

    // A stay the channel manager imported as «direct» was sold elsewhere: CasaZen does not collect it.
    private async Task<bool> IsImportedAsync(Booking booking, CancellationToken ct) =>
        !string.IsNullOrWhiteSpace(booking.OctorateReservationId)
        && !await db.OctorateBookingSyncs.AnyAsync(s => s.BookingId == booking.Id && s.OrgId == booking.OrgId, ct);
}

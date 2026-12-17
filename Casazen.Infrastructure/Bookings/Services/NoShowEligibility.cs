using System.Text.Json;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Events;
using Casazen.Core.Exceptions;
using Casazen.Core.Features;
using Casazen.Core.GuestPortal;
using Casazen.Core.Regulatory;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Events;
using Casazen.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Bookings.Services;

internal static class NoShowEligibility
{
    internal static async Task<DomainException?> ErrorAsync(
        AppDbContext db, Booking stay, TimeProvider clock, IFeatureFlags? flags, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var today = RomeCalendar.TodayAt(now);
        var automatic = stay.Status == BookingStatus.CheckedIn && flags?.IsEnabled(FeatureFlags.BookingFlowAgreedTimes) == true
            && today.Date == stay.CheckInDate.Date && stay.ArrivedAt is { } arrival && arrival <= now.UtcDateTime
            && LocalDay(stay, now.UtcDateTime) == stay.CheckInDate.Date && LocalDay(stay, arrival) == stay.CheckInDate.Date
            && stay.NoShowAt == null && stay.CheckedOutAt == null && stay.CancelledAt == null && stay.CheckoutWizardStartedAt == null
            && stay.OctorateReservationId == null && await HasAutomaticArrivalAsync(db, stay, arrival, ct);

        var sent = await StayLifecycleService.IsAlloggiatiSentAsync(db, stay.Id, ct);
        if (automatic && !sent)
        {
            sent = await db.AlloggiatiSendAttempts.AnyAsync(a => a.OrgId == stay.OrgId && a.BookingId == stay.Id, ct)
                || await db.AlloggiatiWebReports.AnyAsync(r => r.OrgId == stay.OrgId && r.BookingId == stay.Id &&
                    (r.Status != AlloggiatiWebStatus.DaInviare && r.Status != AlloggiatiWebStatus.DaInviareManualmente
                     || r.ReceiptId != null || r.ManuallyCompleted || r.ReportedAt != null || r.ConfirmationNumber != null), ct);

            if (!sent)
                automatic = !await HasStayActivityAsync(db, stay, stay.ArrivedAt!.Value, ct);
        }
        return CheckInReadinessRules.NoShowError(stay, today, sent, automatic);
    }

    private static DateTime LocalDay(Booking stay, DateTime utc) =>
        TimeZoneInfo.ConvertTimeFromUtc(utc, RomeCalendar.ZoneOf(stay.Property.Timezone)).Date;

    private static async Task<bool> HasAutomaticArrivalAsync(AppDbContext db, Booking stay, DateTime arrival, CancellationToken ct)
    {
        var events = await db.OutboxEvents.AsNoTracking()
            .Where(e => e.OrgId == stay.OrgId && e.EntityId == stay.Id &&
                (e.EventType == DomainEventType.CheckInCompleted || e.EventType == DomainEventType.BookingNoShowMarked))
            .Take(2).ToListAsync(ct);
        // Wait for the first dispatch: a late check-in handler could otherwise trigger an action after the correction.
        if (events.Count != 1 || events[0] is not { EventType: DomainEventType.CheckInCompleted, DispatchedAt: not null, DeadLettered: false } row
            || row.DedupKey != BookingEvents.DedupKeyOf(DomainEventType.CheckInCompleted, stay))
            return false;

        try
        {
            var payload = JsonSerializer.Deserialize<BookingEventPayload>(row.PayloadJson, DomainEventRecorder.PayloadJsonOptions);
            // PostgreSQL timestamps are stored to the microsecond, the JSON timestamp can have one more digit.
            if (payload?.AutomaticArrivalAt is not { Kind: DateTimeKind.Utc } recorded ||
                recorded.Ticks / TimeSpan.TicksPerMicrosecond != arrival.Ticks / TimeSpan.TicksPerMicrosecond ||
                payload != (BookingEventPayload.Of(stay, BookingEventOrigin.System) with { AutomaticArrivalAt = recorded }))
                return false;
        }
        catch (JsonException)
        {
            return false;
        }

        var eventKey = row.Id.ToString("D");
        return !await db.RoutineExecutions.AnyAsync(r => r.OrgId == stay.OrgId && r.EventId == eventKey, ct);
    }

    private static Task<bool> HasStayActivityAsync(AppDbContext db, Booking stay, DateTime arrival, CancellationToken ct)
    {
        var day = DateOnly.FromDateTime(stay.CheckInDate);
        var id = stay.Id;
        var org = stay.OrgId;
        // A prepayment is independent of attendance. Never undo check-in collections, release records or downstream work.
        return db.Bookings.AnyAsync(b => b.OrgId == org && b.Id == id && (
            db.StayCheckouts.Any(x => x.OrgId == org && x.BookingId == id)
            || db.StayGuests.Any(x => x.OrgId == org && x.BookingId == id)
            || db.GuestCheckInSessions.Any(x => x.OrgId == org && x.BookingId == id &&
                (x.CompletedAt != null || x.Status == GuestCheckInSessionStatus.Completo || x.Status == GuestCheckInSessionStatus.AlloggiatiInviato))
            || db.BiometricVerificationLogs.Any(x => x.OrgId == org && x.BookingId == id)
            || db.AccessCodeReleaseLogs.Any(x => x.OrgId == org && x.BookingId == id)
            || db.ComplianceSendLogEntries.Any(x => x.OrgId == org && x.BookingId == id)
            || db.SwissNotificationDeclarations.Any(x => x.OrgId == org && x.PropertyId == b.PropertyId && x.ArrivalDay == day)
            || db.SwissNotificationFileEvents.Any(x => x.OrgId == org && x.PropertyId == b.PropertyId && x.ArrivalDay == day)
            || db.SwissComplianceReceipts.Any(x => x.OrgId == org && x.PropertyId == b.PropertyId && x.ReportDate == b.CheckInDate)
            || db.OctorateBookingSyncs.Any(x => x.OrgId == org && x.BookingId == id)
            || db.StayGuestOctorateLinks.Any(x => x.OrgId == org && x.BookingId == id)
            || db.OctorateStayStateSyncs.Any(x => x.OrgId == org && x.BookingId == id)
            || db.Payments.Any(p => p.OrgId == org && p.BookingId == id &&
                (p.Status != PaymentStatus.Completed || p.Method == PaymentMethod.CashOnArrival || p.CreatedAt >= arrival
                 || p.ProcessedAt == null || p.ProcessedAt >= arrival || p.RefundedAmount != 0))
            || db.PaymentRefunds.Any(x => x.OrgId == org && x.Payment.BookingId == id)
            || db.StayTouristTaxes.Any(x => x.OrgId == org && x.BookingId == id)
            || db.FiscalDocuments.Any(x => x.OrgId == org && x.BookingId == id)
            || db.StayCleanings.Any(x => x.OrgId == org && x.BookingId == id)
            || db.ServiceRequests.Any(x => x.OrgId == org && x.BookingId == id)
            // A paid early entrance can already have been used before the host marks the order fulfilled.
            || db.GuestHostExtraOrders.Any(x => x.OrgId == org && x.BookingId == id &&
                (x.CreatedAt >= arrival || x.Status == GuestHostExtraStatus.Paid || x.Status == GuestHostExtraStatus.Fulfilled
                 || x.Status == GuestHostExtraStatus.CapturePending || x.StripeIntentId != null))), ct);
    }
}

using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Regulatory;
using Casazen.Core.Services;
using Casazen.Core.TouristTax;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Services;

/// <inheritdoc cref="IBookingTimelineService"/>
/// <remarks>
/// The base timeline has up to seven queries whatever the length of the history: the booking, its payments, its refunds, and, for a stay that is confirmed or
/// later, its check-in links, what the completed check-in received and its Alloggiati reports. Every read is of the booking's org; the entries are built by
/// <see cref="BookingTimeline"/>. Of the guest only the kind of document is read, never its data, and of the property only its country.
/// </remarks>
public sealed partial class BookingTimelineService(AppDbContext db, TimeProvider? timeProvider = null) : IBookingTimelineService
{
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;

    public async Task<IReadOnlyList<BookingTimelineEvent>?> GetAsync(
        Guid bookingId,
        bool includeAmounts,
        CancellationToken cancellationToken = default,
        bool includeOperations = false,
        bool includeServices = false,
        bool includeRoutines = false,
        bool includeAgreedTimes = false)
    {
        var found = await db.Bookings
            .AsNoTracking()
            .Where(b => b.Id == bookingId)
            .Select(b => new { Booking = b, b.Property.Country })
            .FirstOrDefaultAsync(cancellationToken);
        if (found is null)
            return null;

        var booking = found.Booking;

        var now = _clock.GetUtcNow();
        var orgId = booking.OrgId;

        var payments = (await db.Payments
                .AsNoTracking()
                .Where(p => p.OrgId == orgId && p.BookingId == bookingId)
                .Select(p => new { p.Status, p.Method, p.Amount, p.ProcessedAt, p.CreatedAt, p.Description, ThroughStripe = p.StripePaymentIntentId != null })
                .ToListAsync(cancellationToken))
            .Select(p => new BookingTimelinePayment(p.Status, p.Method, p.Amount, p.ProcessedAt ?? p.CreatedAt)
            {
                ThroughStripe = p.ThroughStripe,
                WithPaymentLink = p.ThroughStripe && p.Description == BookingPaymentLinkService.PaymentDescription,
            })
            .ToList();

        var refunds = (await db.PaymentRefunds
                .AsNoTracking()
                .Where(r => r.OrgId == orgId && r.Payment.BookingId == bookingId)
                .Select(r => new { r.Status, r.Amount, r.CompletedAt, r.CreatedAt })
                .ToListAsync(cancellationToken))
            .Select(r => new BookingTimelineRefund(r.Status, r.Amount, r.CompletedAt ?? r.CreatedAt))
            .ToList();

        // The link and the Alloggiati communication exist for a stay that is confirmed or later: a request, a hold or a cancelled booking has none.
        // The Alloggiati communication goes to the Italian Questura: a stay in a property abroad (Switzerland notifies its canton) has no entry for it.
        var checkIn = new BookingTimelineCheckIn(HostTodayCheckInState.NotSent, null, null);
        BookingTimelineAlloggiati? alloggiati = null;
        if (booking.Status is BookingStatus.Confirmed or BookingStatus.CheckedIn or BookingStatus.CheckedOut)
        {
            checkIn = CheckInOf(await LoadSessionsAsync(orgId, bookingId, cancellationToken), now.UtcDateTime);
            if (checkIn.State == HostTodayCheckInState.Completed)
                checkIn = await WithReceivedDocumentsAsync(checkIn, booking, cancellationToken);
            if (TouristTaxComune.IsItalianCountry(found.Country))
                alloggiati = await AlloggiatiOfAsync(booking, cancellationToken);
        }

        var facts = new BookingTimelineFacts(payments, refunds, checkIn, alloggiati);
        if (includeOperations)
            facts = await WithOperationsAsync(facts, booking, includeServices, includeRoutines, includeAgreedTimes, includeAmounts, cancellationToken);

        return BookingTimeline.Build(booking, facts, now, includeAmounts);
    }

    private async Task<List<GuestCheckInSession>> LoadSessionsAsync(Guid orgId, Guid bookingId, CancellationToken cancellationToken) =>
        await db.GuestCheckInSessions
            .AsNoTracking()
            .Where(s => s.OrgId == orgId && s.BookingId == bookingId)
            .Select(s => new GuestCheckInSession
            {
                Id = s.Id,
                Status = s.Status,
                ExpiresAt = s.ExpiresAt,
                SentAt = s.SentAt,
                LinkEmailStatus = s.LinkEmailStatus,
                CompletedAt = s.CompletedAt,
                CreatedAt = s.CreatedAt,
            })
            .ToListAsync(cancellationToken);

    private async Task<BookingTimelineCheckIn> WithReceivedDocumentsAsync(BookingTimelineCheckIn checkIn, Booking booking, CancellationToken cancellationToken) =>
        checkIn with
        {
            DocumentType = await db.Guests
                .AsNoTracking()
                .Where(g => g.OrgId == booking.OrgId && g.Id == booking.GuestId)
                .Select(g => g.DocumentType)
                .FirstOrDefaultAsync(cancellationToken),
            WithSelfie = await db.BiometricVerificationLogs
                .AnyAsync(l => l.OrgId == booking.OrgId && l.BookingId == booking.Id && l.Method == VerificationMethod.Biometric, cancellationToken),
        };

    private static BookingTimelineCheckIn CheckInOf(IReadOnlyList<GuestCheckInSession> sessions, DateTime nowUtc)
    {
        var state = HostTodayService.StateOf(sessions, nowUtc);
        var counting = (state == HostTodayCheckInState.Completed ? sessions.Where(s => s.IsCompleted) : sessions)
            .OrderByDescending(s => s.CreatedAt)
            .ThenByDescending(s => s.Id)
            .FirstOrDefault();
        if (counting is null)
            return new BookingTimelineCheckIn(state, null, null);

        var linkAt = counting.LinkEmailStatus == GuestCheckInLinkEmailStatus.Failed ? (DateTime?)null : counting.SentAt ?? counting.CreatedAt;
        return new BookingTimelineCheckIn(state, linkAt, counting.CompletedAt);
    }

    // The report that stands for the booking (the same one the Alloggiati page and the Home read).
    private async Task<BookingTimelineAlloggiati> AlloggiatiOfAsync(Booking booking, CancellationToken cancellationToken)
    {
        var reports = await db.AlloggiatiWebReports
            .AsNoTracking()
            .Where(r => r.OrgId == booking.OrgId && r.BookingId == booking.Id)
            .Select(r => new AlloggiatiWebReport
            {
                Id = r.Id,
                GuestId = r.GuestId,
                Status = r.Status,
                ReportedAt = r.ReportedAt,
                UpdatedAt = r.UpdatedAt,
            })
            .ToListAsync(cancellationToken);

        var report = AlloggiatiStatusRules.SlotReport(reports, booking.GuestId);
        return new BookingTimelineAlloggiati(report?.Status, report?.ReportedAt);
    }
}

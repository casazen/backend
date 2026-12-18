using Casazen.Core.Bookings.Contracts;
using Casazen.Core.Bookings.Enums;
using Casazen.Core.Bookings.Services;
using Casazen.Core.Entities;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Bookings.Services;

public sealed class BookingWorkspaceService(AppDbContext db) : IBookingWorkspaceService
{
    public async Task<BookingMoneySummary?> GetMoneyAsync(Guid orgId, Guid bookingId, CancellationToken ct = default) =>
        (await LoadAsync(orgId, bookingId, ct)) is { } booking ? BookingMoney.Summarize(MoneyFactsOf(booking)) : null;

    public async Task<BookingSummaryFacts?> GetSummaryAsync(Guid orgId, Guid bookingId, CancellationToken ct = default)
    {
        var booking = await LoadAsync(orgId, bookingId, ct);
        if (booking is null)
            return null;

        var notes = await db.BookingNotes.AsNoTracking()
            .Where(n => n.OrgId == orgId && n.BookingId == bookingId && n.Audience == BookingNoteAudience.Staff)
            .OrderBy(n => n.CreatedAt)
            .Select(n => n.Text)
            .ToListAsync(ct);

        return new BookingSummaryFacts(
            BookingCodes.Format(booking.BookingCode),
            booking.Property.Name,
            booking.Property.ShortCode,
            DateOnly.FromDateTime(booking.CheckInDate),
            DateOnly.FromDateTime(booking.CheckOutDate),
            booking.NumberOfGuests,
            $"{booking.Guest.FirstName} {booking.Guest.LastName}".Trim(),
            booking.Source,
            booking.ChannelLabel,
            BookingExternalCodes.Of(booking.ExternalId, booking.ICalFeedId, booking.OctorateReservationId),
            booking.Status,
            BookingMoney.Summarize(MoneyFactsOf(booking)),
            notes);
    }

    private async Task<Booking?> LoadAsync(Guid orgId, Guid bookingId, CancellationToken ct) =>
        await db.Bookings.AsNoTracking()
            .Include(b => b.Property)
            .Include(b => b.Guest)
            .Include(b => b.Payments)
            .AsSplitQuery()
            .FirstOrDefaultAsync(b => b.Id == bookingId && b.OrgId == orgId, ct);

    private static BookingMoneyFacts MoneyFactsOf(Booking booking) => new(
        booking.TotalPrice,
        booking.BasePrice,
        booking.CleaningFee,
        booking.TouristTax,
        StayCurrency.ForProperty(booking.Property),
        OtaChannelActionPolicy.IsChannelBooking(booking),
        booking.OtaCompanyCollect,
        booking.OtaCommission,
        DateOnly.FromDateTime(booking.CheckInDate),
        booking.Property.Timezone,
        booking.Payments
            .Select(p => new BookingMoneyPayment(p.Status, p.Amount, p.RefundedAmount, p.ProcessedAt, p.StripePaymentIntentId != null))
            .ToList());
}

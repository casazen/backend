using Casazen.Core.Bookings.Contracts;
using Casazen.Core.Bookings.Enums;
using Casazen.Core.Bookings.Services;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Services;
using Casazen.Core.TouristTax;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Bookings.Services;

public sealed class BookingWorkspaceService(
    AppDbContext db, IStayTouristTaxService? touristTax = null, ITouristTaxCollectionService? taxCollection = null) : IBookingWorkspaceService
{
    public async Task<BookingMoneySummary?> GetMoneyAsync(Guid orgId, Guid bookingId, CancellationToken ct = default)
    {
        var booking = await LoadAsync(orgId, bookingId, ct);
        if (booking is null)
            return null;

        var issued = await (
                from line in db.FiscalDocumentLines.AsNoTracking()
                join document in db.FiscalDocuments.AsNoTracking() on line.DocumentId equals document.Id
                where document.OrgId == orgId && document.BookingId == bookingId
                    && (document.Purpose == FiscalDocumentPurpose.GuestStay || document.Purpose == FiscalDocumentPurpose.GuestExtraSupplement)
                    && document.Status == FiscalDocumentStatus.Issued && !document.CreditedInFull
                    && (document.Kind == FiscalDocumentKind.Invoice || document.Kind == FiscalDocumentKind.Receipt)
                select new BookingIssuedFiscalLine(line.LineType, document.Number, document.IssueDate)
                {
                    Description = line.Description,
                    ExtraOrderId = document.SupplementForExtraOrderId,
                })
            .ToListAsync(ct);
        return BookingLineFiscalRules.WithFiscal(await SummarizeAsync(booking, ct), issued, booking.Status == BookingStatus.Cancelled);
    }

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
            await SummarizeAsync(booking, ct),
            notes);
    }

    private async Task<BookingMoneySummary> SummarizeAsync(Booking booking, CancellationToken ct)
    {
        var charges = (await BookingMoneyCharges.OfAsync(db, booking.OrgId, [booking.Id], ct))[booking.Id];
        return BookingMoney.Summarize(BookingMoney.FactsOf(booking, charges, await TaxOfAsync(booking, ct)));
    }

    private async Task<BookingMoneyTax?> TaxOfAsync(Booking booking, CancellationToken ct)
    {
        if (touristTax is null || taxCollection is null
            || booking.Status is not (BookingStatus.Confirmed or BookingStatus.CheckedIn or BookingStatus.CheckedOut) || booking.NoShowAt is not null)
            return null;
        var tax = await touristTax.GetAsync(booking.Id, ct);
        var collection = await taxCollection.GetForHostAsync(booking.Id, tax, ct);
        var taxed = tax.Guests.Where(g => g.Amount > 0m).ToList();
        return new BookingMoneyTax(
            tax.Collector,
            tax.AmountDue,
            Math.Max(0m, collection.CollectedAmount - collection.RefundedAmount - collection.ReturnedAmount),
            collection.Status == TouristTaxCollectionStatus.PaidAtProperty,
            collection.CollectedAt,
            taxed.Count,
            tax.Guests.Count(g => g.Amount is 0m),
            tax.TaxableNights,
            BookingMoney.RatePerNight(taxed.Select(g => (g.Amount!.Value, g.TaxableNights))));
    }

    private async Task<Booking?> LoadAsync(Guid orgId, Guid bookingId, CancellationToken ct) =>
        await db.Bookings.AsNoTracking()
            .Include(b => b.Property)
            .Include(b => b.Guest)
            .Include(b => b.Payments)
            .AsSplitQuery()
            .FirstOrDefaultAsync(b => b.Id == bookingId && b.OrgId == orgId, ct);
}

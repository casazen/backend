using Casazen.Core.Entities;
using Casazen.Core.Options;
using Casazen.Core.Services;
using Casazen.Core.TouristTax;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Services;

internal static class SwissStayTouristTax
{
    private const int TicinoMinimumAge = 14;

    internal static async Task<Quote> QuoteAsync(
        AppDbContext db, SwissTouristTaxOptions rules, Guid orgId, Guid bookingId, string? municipality,
        DateTime arrival, DateTime departure, int guests, bool declaredAllAdults, CancellationToken ct)
    {
        if (guests <= 0 || string.IsNullOrWhiteSpace(municipality))
            return Unavailable(TouristTaxQuoteStatus.RateUnavailable);

        var canton = await db.SwissMunicipalities.AsNoTracking()
            .Where(m => m.MunicipalityCode == municipality.Trim())
            .Select(m => m.CantonCode)
            .FirstOrDefaultAsync(ct);
        var checkIn = RomeCalendar.DateInRome(arrival);
        var checkOut = RomeCalendar.DateInRome(departure);
        var nights = checkOut.DayNumber - checkIn.DayNumber;
        if (rules.TaxOf(canton, checkIn, nights, 1) is not { } each)
            return Unavailable(TouristTaxQuoteStatus.RateUnavailable);

        if (!string.Equals(canton, "TI", StringComparison.OrdinalIgnoreCase))
            return Calculated(Enumerable.Range(0, guests).Select(position => new TouristTaxGuestLine(position, nights, each, false)).ToList());

        // Ticino LTur arts. 21–22: stays of at least three months use a flat charge, not this per-night estimate.
        if (checkOut >= checkIn.AddMonths(3))
            return Unavailable(TouristTaxQuoteStatus.RateUnavailable);

        var roster = await db.StayGuests.IgnoreQueryFilters([AppDbContext.TenantQueryFilter]).AsNoTracking()
            .Where(g => g.OrgId == orgId && g.BookingId == bookingId)
            .OrderBy(g => g.Position)
            .Select(g => new { g.Position, g.DateOfBirth })
            .ToListAsync(ct);
        if (roster.Count != guests || roster.Any(g => StayTouristTaxService.AgeAt(g.DateOfBirth, checkIn) is null))
        {
            // With incomplete check-in data, only an explicit and uncontradicted all-adult booking is safe to quote.
            if (!declaredAllAdults || roster.Count > guests ||
                roster.Any(g => StayTouristTaxService.AgeAt(g.DateOfBirth, checkIn) is < TouristTaxCalculator.AdultAge))
                return Unavailable(TouristTaxQuoteStatus.ChildAgesRequired);

            return Calculated(Enumerable.Range(0, guests).Select(position => new TouristTaxGuestLine(position, nights, each, false)).ToList());
        }

        var lines = roster.Select(g =>
        {
            if (StayTouristTaxService.AgeAt(g.DateOfBirth, checkIn) is >= TicinoMinimumAge)
                return new TouristTaxGuestLine(g.Position, nights, each, false);

            var birthday = DateOnly.FromDateTime(g.DateOfBirth!.Value).AddYears(TicinoMinimumAge);
            var taxableNights = Math.Max(0, checkOut.DayNumber - birthday.DayNumber);
            var amount = taxableNights == 0 ? 0m : rules.TaxOf(canton, birthday, taxableNights, 1) ?? 0m;
            return new TouristTaxGuestLine(g.Position, taxableNights, amount, taxableNights == 0);
        }).ToList();
        return Calculated(lines);
    }

    internal static bool DeclaredAllAdults(BookingSource source, string? octorateReservationId, int guests, int adults, int children) =>
        string.IsNullOrEmpty(octorateReservationId)
        && source is BookingSource.Direct or BookingSource.Manual or BookingSource.Local
        && adults == guests && children == 0;

    private static Quote Calculated(IReadOnlyList<TouristTaxGuestLine> guests) =>
        new(TouristTaxQuoteStatus.Calculated, guests.Sum(guest => guest.Amount), guests);

    private static Quote Unavailable(TouristTaxQuoteStatus status) => new(status, null, []);

    internal sealed record Quote(TouristTaxQuoteStatus Status, decimal? Amount, IReadOnlyList<TouristTaxGuestLine> Guests);
}

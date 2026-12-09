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
    internal const int TicinoMinimumAge = 14;

    private const string Ticino = "TI";

    internal static TouristTaxQuote QuoteStay(SwissTouristTaxOptions rules, SwissPlace? place, TouristTaxStay stay)
    {
        if (place is not { IsKnown: true, CantonCode: { } found })
            return NotQuoted(TouristTaxQuoteStatus.RateUnavailable, stay, null, SwissTouristTaxGap.MunicipalityUnknown);

        var canton = found.Trim().ToUpperInvariant();
        if (rules.TaxOf(canton, stay.CheckIn, stay.Nights, 1) is null)
            return NotQuoted(TouristTaxQuoteStatus.RateUnavailable, stay, canton, SwissTouristTaxGap.CantonRateUnknown);

        var ageRules = AgeRulesApply(canton) && stay.Children > 0;
        var taxable = stay.Guests;
        if (AgeRulesApply(canton))
        {
            // Ticino LTur arts. 21–22: stays of at least three months use a flat charge, not this per-night estimate.
            if (stay.CheckOut >= stay.CheckIn.AddMonths(3))
                return NotQuoted(TouristTaxQuoteStatus.RateUnavailable, stay, canton, SwissTouristTaxGap.TicinoLongStay);
            if (stay.Children > 0 && (stay.ChildrenAges is not { } ages || ages.Count != stay.Children))
                return NotQuoted(TouristTaxQuoteStatus.ChildAgesRequired, stay, canton, SwissTouristTaxGap.None) with { AgeRulesApply = true };

            taxable = stay.Adults + (stay.ChildrenAges ?? []).Count(age => age >= TicinoMinimumAge);
        }

        var amount = taxable == 0 ? 0m : rules.TaxOf(canton, stay.CheckIn, stay.Nights, taxable) ?? 0m;
        return new TouristTaxQuote(
            TouristTaxQuoteStatus.Calculated, amount, stay.Nights, rules.TaxedNights(canton, stay.CheckIn, stay.Nights), ageRules, [], [])
        {
            Switzerland = new SwissStayTouristTaxView(canton, SwissTouristTaxGap.None),
        };
    }

    private static TouristTaxQuote NotQuoted(TouristTaxQuoteStatus status, TouristTaxStay stay, string? canton, SwissTouristTaxGap gap) =>
        new(status, null, stay.Nights, 0, false, [], []) { Switzerland = new SwissStayTouristTaxView(canton, gap) };

    internal static async Task<Quote> QuoteAsync(
        AppDbContext db, SwissTouristTaxOptions rules, Guid orgId, Guid bookingId, SwissPlaceLookup property,
        DateTime arrival, DateTime departure, int guests, bool declaredAllAdults, CancellationToken ct)
    {
        // The canton is where the one resolver of a Swiss property places it (its stored municipality, else the one its postal code and city give): the police notification and the
        // Ticino count read the same place, so a flat they take for Ticino is never one whose tax is unknown for want of a stored municipality.
        var place = (await new PropertySwissPlaceResolver(db).ResolveManyAsync([property], ct)).GetValueOrDefault(property.PropertyId);
        if (place is not { IsKnown: true, CantonCode: { } found })
            return Unavailable(TouristTaxQuoteStatus.RateUnavailable, null, SwissTouristTaxGap.MunicipalityUnknown);

        var canton = found.Trim().ToUpperInvariant();
        var checkIn = RomeCalendar.DateInRome(arrival);
        var checkOut = RomeCalendar.DateInRome(departure);
        var nights = checkOut.DayNumber - checkIn.DayNumber;
        if (guests <= 0)
            return Unavailable(TouristTaxQuoteStatus.RateUnavailable, canton, SwissTouristTaxGap.None);
        if (rules.TaxOf(canton, checkIn, nights, 1) is not { } each)
            return Unavailable(TouristTaxQuoteStatus.RateUnavailable, canton, SwissTouristTaxGap.CantonRateUnknown);

        if (canton != Ticino)
            return Calculated(canton, Enumerable.Range(0, guests).Select(position => new TouristTaxGuestLine(position, nights, each, false)).ToList());

        // Ticino LTur arts. 21–22: stays of at least three months use a flat charge, not this per-night estimate.
        if (checkOut >= checkIn.AddMonths(3))
            return Unavailable(TouristTaxQuoteStatus.RateUnavailable, canton, SwissTouristTaxGap.TicinoLongStay);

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
                return Unavailable(TouristTaxQuoteStatus.ChildAgesRequired, canton, SwissTouristTaxGap.None);

            return Calculated(canton, Enumerable.Range(0, guests).Select(position => new TouristTaxGuestLine(position, nights, each, false)).ToList());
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
        return Calculated(canton, lines);
    }

    internal static bool AgeRulesApply(string? canton) => string.Equals(canton, Ticino, StringComparison.OrdinalIgnoreCase);

    internal static bool DeclaredAllAdults(BookingSource source, string? octorateReservationId, int guests, int adults, int children) =>
        string.IsNullOrEmpty(octorateReservationId)
        && source is BookingSource.Direct or BookingSource.Manual or BookingSource.Local
        && adults == guests && children == 0;

    /// <summary>
    /// The channels that collect the tax of the organization's Swiss stays: the list its issuer confirmed, else the shipped default. The guest documents, the collection and
    /// the check-in wizard read this one answer, so they never disagree on who collects.
    /// </summary>
    internal static async Task<IReadOnlyList<BookingSource>> PlatformCollectedAsync(
        AppDbContext db, IGuestDocumentLineBuilder documentLines, Guid orgId, CancellationToken ct)
    {
        var profile = await db.OrgFiscalIssuerProfiles
            .IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
            .AsNoTracking()
            .OfOrganization(orgId)
            .FirstOrDefaultAsync(ct);
        return documentLines.PlatformCollectedChannelsOf(
            profile ?? new OrgFiscalIssuerProfile { OrgId = orgId, CountryCode = FiscalDocumentRules.Switzerland });
    }

    private static Quote Calculated(string canton, IReadOnlyList<TouristTaxGuestLine> guests) =>
        new(TouristTaxQuoteStatus.Calculated, guests.Sum(guest => guest.Amount), guests, canton, SwissTouristTaxGap.None);

    private static Quote Unavailable(TouristTaxQuoteStatus status, string? canton, SwissTouristTaxGap gap) => new(status, null, [], canton, gap);

    internal sealed record Quote(
        TouristTaxQuoteStatus Status,
        decimal? Amount,
        IReadOnlyList<TouristTaxGuestLine> Guests,
        string? Canton,
        SwissTouristTaxGap Gap);
}

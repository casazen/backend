using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Services;
using Casazen.Core.TouristTax;
using Casazen.Core.TouristTax.Contracts;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.TouristTax.Services;

public sealed class TouristTaxInUseService(
    AppDbContext db,
    ITouristTaxQuoteService quotes,
    IGuestDocumentLineBuilder documentLines,
    TimeProvider timeProvider) : ITouristTaxInUseService
{
    private static readonly BookingSource[] Channels = [BookingSource.Airbnb, BookingSource.BookingCom, BookingSource.Direct];

    public async Task<TouristTaxInUse> GetAsync(HostScope scope, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        var properties = await db.Properties.AsNoTracking()
            .Where(p => p.OrgId == scope.OrgId)
            .InScope(scope)
            .Where(PropertyRentalModeRules.IsShortRent)
            .ToListAsync(ct);
        var today = timeProvider.TodayInRomeAsDateOnly();
        var declared = await db.OrgTouristTaxRates.AsNoTracking().Where(r => r.OrgId == scope.OrgId).ToListAsync(ct);
        var issuer = await db.OrgFiscalIssuerProfiles.AsNoTracking().OfOrganization(scope.OrgId).FirstOrDefaultAsync(ct);
        var rules = await db.TouristTaxChannelRules.AsNoTracking().Where(r => r.IsActive).ToListAsync(ct);

        var comuni = new List<TouristTaxComuneInUse>();
        foreach (var group in properties.GroupBy(PlaceOf))
        {
            var first = group.OrderBy(p => p.CreatedAt).ThenBy(p => p.Id).First();
            comuni.Add(new TouristTaxComuneInUse(
                first.ComuneIstatCode,
                first.City,
                group.Key.Country,
                group.Count(),
                await RatesOfAsync(TouristTaxComune.ForProperty(first), declared, today, ct),
                CollectorsOf(first, rules, issuer, scope.OrgId)));
        }

        return new TouristTaxInUse([.. comuni.OrderBy(c => c.City, StringComparer.CurrentCultureIgnoreCase).ThenBy(c => c.IstatCode, StringComparer.Ordinal)]);
    }

    private static (string Country, string Place) PlaceOf(Property property)
    {
        var country = TouristTaxComune.IsItalianCountry(property.Country) ? "IT" : property.Country!.Trim().ToUpperInvariant();
        var code = property.ComuneIstatCode?.Trim();
        return (country, string.IsNullOrEmpty(code) ? TouristTaxComune.NormalizeName(property.City) : code);
    }

    // As the calculation of a stay: the rates the organization declared count only where no official rate is in force.
    private async Task<IReadOnlyList<TouristTaxRate>> RatesOfAsync(
        TouristTaxComune comune, IReadOnlyList<OrgTouristTaxRate> declared, DateOnly today, CancellationToken ct)
    {
        if (comune.IsEmpty)
            return [];

        var official = await quotes.GetRatesInForceAsync(comune, today, ct);
        return official.Count > 0
            ? official
            : TouristTaxCalculator.RatesInForce([.. declared.Select(r => r.ToTransientRate()).Where(comune.Matches)], today);
    }

    private IReadOnlyList<TouristTaxChannelCollector> CollectorsOf(
        Property property, IReadOnlyList<TouristTaxChannelRule> rules, OrgFiscalIssuerProfile? issuer, Guid orgId)
    {
        var istatCode = property.ComuneIstatCode?.Trim();
        var swiss = SwissPlace.IsSwissCountry(property.Country);

        // The list of the portals belongs to the country of the issuer: a house in the other country follows the default of its own.
        var ownCountry = swiss == FiscalDocumentRules.IsSwiss(issuer?.CountryCode);
        var portals = documentLines.PlatformCollectedChannelsOf(ownCountry && issuer is not null
            ? issuer
            : new OrgFiscalIssuerProfile { OrgId = orgId, CountryCode = swiss ? FiscalDocumentRules.Switzerland : FiscalDocumentRules.Italy });
        var comuni = ownCountry ? issuer?.PortalTouristTaxComuni ?? [] : [];

        return [.. Channels.Select(channel =>
        {
            var rule = string.IsNullOrEmpty(istatCode) ? null : rules.FirstOrDefault(r => r.Channel == channel && r.IstatCode == istatCode);
            var collector = TouristTaxCollectorRules.Decide(channel, rule, declared: null).Collector;
            if (collector is null && ItalianPortalTouristTax.OrganizationCollects(channel, portals, swiss ? [] : comuni, istatCode))
                collector = TouristTaxCollector.Channel;
            return new TouristTaxChannelCollector(channel.ToString(), collector?.ToString());
        })];
    }
}

using System.Globalization;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Options;
using Casazen.Core.Repositories;
using Casazen.Core.Services;
using Casazen.Core.SiteProfile;
using Casazen.Core.TouristTax;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;

namespace Casazen.Infrastructure.Services;

/// <inheritdoc cref="IPublicSiteSearchService"/>
/// <remarks>
/// <para>Reads, whatever the number of houses (at most 50): the published houses of the org, the taken nights of all of them
/// (<see cref="PublicOccupancyReader"/>, two queries), the prices the hosts confirmed (one), the rules of the nights of all of them
/// (<see cref="IPropertyDayRuleService.GetRulesForSiteAsync"/>, one read for the whole search, never one per house; the prices a host wrote in its
/// calendar are the ones of these rules), the tourist tax rates of the period (one) and the ratings (one). The decisions are
/// <see cref="PublicStayPlanner"/>: no price or availability rule lives here, so the list, the calendar and the quote of the checkout
/// cannot disagree.</para>
/// <para>Anonymous: the tenant filter is off, so every query names the org (a signed-in host of another org who looks at a site must get the
/// answer everybody gets). The search and the calendar are kept for a few seconds in <see cref="PublicReadCache"/>.</para>
/// </remarks>
public sealed class PublicSiteSearchService(
    AppDbContext db,
    ITouristTaxRateRepository taxRates,
    IConfiguration configuration,
    PublicReadCache cache,
    IPropertyDayRuleService dayRules,
    TimeProvider? timeProvider = null,
    IOptions<SwissTouristTaxOptions>? swissTouristTax = null,
    DemoBookingSite? demoSite = null) : IPublicSiteSearchService
{
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;
    private readonly PublicOccupancyReader _occupancy = new(db, configuration, timeProvider);

    private bool Bookable(Org? org) => org is null || org.CanTakeDirectPayments || demoSite?.Includes(org) == true;

    private const int AlternativeLookBehindDays = 21;

    public async Task<PublicStaysResult> SearchStaysAsync(Org org, PublicStaysCriteria criteria, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(org);
        ArgumentNullException.ThrowIfNull(criteria);

        var today = _clock.TodayInRomeAsDateOnly();
        ValidateStay(criteria);

        var key = string.Join('|', "stays", org.Id.ToString("N"), today.DayNumber, Bookable(org), CriteriaKey(criteria));
        return await cache.GetOrCreateAsync(key, () => BuildStaysAsync(org, criteria, today));
    }

    public async Task<PublicSiteCalendar> GetSiteCalendarAsync(
        Org org,
        DateOnly? from,
        DateOnly? to,
        int adults,
        int children,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(org);

        var today = _clock.TodayInRomeAsDateOnly();
        var start = from ?? today;
        var end = to ?? start.AddMonths(PublicCalendar.DefaultMonths);
        if (end <= start || end > start.AddMonths(PublicCalendar.MaxMonths))
        {
            throw new DomainRuleException(
                PublicSiteSearchErrorCodes.CalendarRangeInvalid, "PublicCalendarInvalidRange", PublicCalendar.MaxMonths);
        }

        var key = string.Join(
            '|', "site-calendar", org.Id.ToString("N"), today.DayNumber, Bookable(org), start.DayNumber, end.DayNumber, adults, children);
        return await cache.GetOrCreateAsync(key, () => BuildSiteCalendarAsync(org, null, start, end, adults, children, today));
    }

    public async Task<IReadOnlyList<PublicDestination>> GetDestinationsAsync(Guid orgId, CancellationToken cancellationToken = default) =>
        PublicStayPlanner.Destinations(await LoadHousesAsync(orgId, cancellationToken));

    public async Task<PublicStaysResult> SearchPlatformStaysAsync(PublicStaysCriteria criteria, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(criteria);

        var today = _clock.TodayInRomeAsDateOnly();
        ValidateStay(criteria);

        var platform = criteria with { Scope = PublicStaysScope.Platform };
        var key = string.Join('|', "platform-stays", today.DayNumber, CriteriaKey(platform));
        return await cache.GetOrCreateAsync(key, () => BuildStaysAsync(null, platform, today));
    }

    public async Task<PublicSiteCalendar> GetPlatformCalendarAsync(
        string? where,
        DateOnly? from,
        DateOnly? to,
        int adults,
        int children,
        CancellationToken cancellationToken = default)
    {
        var today = _clock.TodayInRomeAsDateOnly();
        var start = from ?? today;
        var end = to ?? start.AddMonths(PublicCalendar.DefaultMonths);
        if (end <= start || end > start.AddMonths(PublicCalendar.MaxMonths))
        {
            throw new DomainRuleException(
                PublicSiteSearchErrorCodes.CalendarRangeInvalid, "PublicCalendarInvalidRange", PublicCalendar.MaxMonths);
        }

        var place = string.IsNullOrWhiteSpace(where) ? null : where.Trim();
        var key = string.Join(
            '|', "platform-calendar", today.DayNumber, start.DayNumber, end.DayNumber, adults, children, place?.ToLowerInvariant());
        return await cache.GetOrCreateAsync(key, () => BuildSiteCalendarAsync(null, place, start, end, adults, children, today));
    }

    public async Task<IReadOnlyList<PublicDestination>> GetPlatformDestinationsAsync(CancellationToken cancellationToken = default)
    {
        var key = string.Join('|', "platform-destinations", _clock.TodayInRomeAsDateOnly().DayNumber);
        return await cache.GetOrCreateAsync(key, async () =>
        {
            var rows = await PublishedHouses(null)
                .OrderBy(p => p.Name)
                .ThenBy(p => p.Id)
                .Take(PublicSiteSearch.MaxPlatformHouses)
                .Select(p => new { p.City, p.Org.StripeConnectedAccountId, p.Org.ConnectChargesEnabled })
                .ToListAsync(CancellationToken.None);
            var cities = rows
                .Where(row => Org.AcceptsDirectPayments(row.StripeConnectedAccountId, row.ConnectChargesEnabled))
                .Select(row => row.City);
            return (IReadOnlyList<PublicDestination>)PublicStayPlanner.DestinationsOfCities(cities)
                .Take(PublicSiteSearch.MaxPlatformDestinations)
                .ToList();
        });
    }

    public async Task<IReadOnlyList<PublicStayCard>?> GetSimilarAsync(
        Guid orgId,
        string propertySlugOrId,
        int max,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(propertySlugOrId))
            return null;

        var houses = await LoadHousesAsync(orgId, cancellationToken);
        var target = Guid.TryParse(propertySlugOrId, out var id)
            ? houses.FirstOrDefault(house => house.Id == id)
            : houses.FirstOrDefault(house => house.Slug == propertySlugOrId);
        if (target is null)
            return null;

        var today = _clock.TodayInRomeAsDateOnly();
        var ids = houses.Select(house => house.Id).ToList();

        var until = today.AddDays(PublicSiteSearch.FromPriceDays);
        var rules = await LoadDayRulesAsync(ids, today, until, cancellationToken);
        var data = new PublicStayData(
            today,
            AcceptsBookings: true,
            Taken: new Dictionary<Guid, IReadOnlySet<DateOnly>>(),
            await LoadHostPricesAsync(ids, today, until, rules, cancellationToken),
            TaxRates: [],
            await LoadRatingsAsync(orgId, ids, cancellationToken),
            rules,
            _clock.GetUtcNow().UtcDateTime);
        return PublicStayPlanner.Similar(target, houses, data, max);
    }

    private async Task<PublicStaysResult> BuildStaysAsync(Org? org, PublicStaysCriteria criteria, DateOnly today)
    {
        var houses = org is null
            ? await LoadPlatformHousesAsync(CancellationToken.None)
            : await LoadHousesAsync(org.Id, CancellationToken.None);
        var ids = houses.Select(house => house.Id).ToList();

        DateOnly from;
        DateOnly to;
        var taxRatesOfPeriod = new List<TouristTaxRate>();
        Func<PublicStayHouse, TouristTaxStay, TouristTaxQuote>? swissTax = null;
        var asked = criteria.CheckIn is { } && criteria.CheckOut is { };
        var nightsAsked = asked ? criteria.CheckOut!.Value.DayNumber - criteria.CheckIn!.Value.DayNumber : 0;
        var length = Math.Max(nightsAsked, houses.Count == 0 ? 1 : houses.Max(house => house.MinNights ?? 1));
        if (asked)
        {
            var checkIn = criteria.CheckIn!.Value;
            var checkOut = criteria.CheckOut!.Value;
            from = Max(today, checkIn.AddDays(-AlternativeLookBehindDays));
            to = Max(from, checkIn.AddDays(PublicSiteSearch.FirstFreeHorizonDays + length + 1));
            if (checkIn >= today && ids.Count > 0)
            {
                taxRatesOfPeriod.AddRange(await taxRates.GetActiveInPeriodAsync(
                    ToStoredDate(checkIn), ToStoredDate(checkOut.AddDays(-1)), CancellationToken.None));
                if (org is not null && demoSite?.Includes(org) == true && ids.All(id => demoSite.Includes(org.Id, id)))
                {
                    foreach (var house in houses)
                    {
                        var comune = new TouristTaxComune(house.ComuneIstatCode, house.City);
                        if (TouristTaxComune.IsItalianCountry(house.Country) && !taxRatesOfPeriod.Any(comune.Matches))
                            taxRatesOfPeriod.AddRange(demoSite.Rates(org.Id, comune));
                    }
                }
                swissTax = await SwissTouristTaxOfAsync(houses, CancellationToken.None);
            }
        }
        else
        {
            from = today;
            to = today.AddDays(PublicSiteSearch.FromPriceDays);
        }

        var rules = await LoadDayRulesAsync(ids, from, to.AddDays(1), CancellationToken.None);
        if (asked && LongestMinimumStay(rules) is var longest && longest > length)
        {
            to = Max(from, criteria.CheckIn!.Value.AddDays(PublicSiteSearch.FirstFreeHorizonDays + longest + 1));
            rules = await LoadDayRulesAsync(ids, from, to.AddDays(1), CancellationToken.None);
        }

        var taken = criteria.CheckIn is null
            ? new Dictionary<Guid, IReadOnlySet<DateOnly>>()
            : await LoadTakenAsync(ids, from, to);
        var data = new PublicStayData(
            today,
            Bookable(org),
            taken,
            await LoadHostPricesAsync(ids, from, to, rules, CancellationToken.None),
            taxRatesOfPeriod,
            await LoadRatingsAsync(org?.Id, ids, CancellationToken.None),
            rules,
            _clock.GetUtcNow().UtcDateTime,
            swissTax);

        var result = PublicStayPlanner.Search(houses, data, criteria, _clock.GetUtcNow().UtcDateTime);
        if (org is null || demoSite?.Includes(org) != true) return result;
        return result with
        {
            Items = result.Items.Select(card => card with { MapAddress = demoSite.MapAddress(org.Id, card.Id) }).ToArray(),
        };
    }

    private async Task<Func<PublicStayHouse, TouristTaxStay, TouristTaxQuote>?> SwissTouristTaxOfAsync(
        IReadOnlyList<PublicStayHouse> houses,
        CancellationToken cancellationToken)
    {
        var swissIds = houses.Where(house => !TouristTaxComune.IsItalianCountry(house.Country)).Select(house => house.Id).ToList();
        if (swissIds.Count == 0)
            return null;

        var lookups = await db.Properties
            .AsNoTracking()
            .IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
            .Where(p => swissIds.Contains(p.Id))
            .Select(p => new SwissPlaceLookup(p.Id, p.Country, p.SwissMunicipalityCode, p.PostalCode, p.City))
            .ToListAsync(cancellationToken);
        var places = await new PropertySwissPlaceResolver(db).ResolveManyAsync(lookups, cancellationToken);
        var rules = swissTouristTax?.Value ?? new SwissTouristTaxOptions();
        return (house, stay) => SwissStayTouristTax.QuoteStay(rules, places.GetValueOrDefault(house.Id), stay);
    }

    private async Task<PublicSiteCalendar> BuildSiteCalendarAsync(
        Org? org,
        string? where,
        DateOnly start,
        DateOnly end,
        int adults,
        int children,
        DateOnly today)
    {
        var houses = org is null
            ? PublicStayPlanner.InPlace(await LoadPlatformHousesAsync(CancellationToken.None), where, lenient: true)
            : await LoadHousesAsync(org.Id, CancellationToken.None);
        var ids = houses.Select(house => house.Id).ToList();
        var first = Max(start, today);

        var days = new List<PublicSiteCalendarDay>();
        if (first < end)
        {
            var rules = await LoadDayRulesAsync(ids, first, end, CancellationToken.None);
            var data = new PublicStayData(
                today,
                Bookable(org),
                await LoadTakenAsync(ids, first, end),
                await LoadHostPricesAsync(ids, first, end, rules, CancellationToken.None),
                TaxRates: [],
                Ratings: new Dictionary<Guid, PublicRatingSummary>(),
                DayRules: rules,
                NowUtc: _clock.GetUtcNow().UtcDateTime);
            days.AddRange(PublicStayPlanner.SiteDays(houses, data, first, end, adults + children));
        }

        return new PublicSiteCalendar(first, end, today, PublicStayPlanner.CurrencyOf(houses), adults, children, days, _clock.GetUtcNow().UtcDateTime);
    }

    private static void ValidateStay(PublicStaysCriteria criteria)
    {
        if (criteria.CheckIn is null && criteria.CheckOut is null)
            return;

        if (criteria.CheckIn is not { } checkIn
            || criteria.CheckOut is not { } checkOut
            || checkOut <= checkIn
            || checkOut.DayNumber - checkIn.DayNumber > TouristTaxCalculator.MaxNights)
        {
            throw new DomainRuleException(
                PublicSiteSearchErrorCodes.StaysDatesInvalid, "PublicStaysDatesInvalid", TouristTaxCalculator.MaxNights);
        }
    }

    private Task<IReadOnlyList<PublicStayHouse>> LoadHousesAsync(Guid orgId, CancellationToken cancellationToken) =>
        LoadHousesCoreAsync(orgId, cancellationToken);

    private Task<IReadOnlyList<PublicStayHouse>> LoadPlatformHousesAsync(CancellationToken cancellationToken) =>
        LoadHousesCoreAsync(null, cancellationToken);

    /// <summary>
    /// The published houses of active orgs: those of one org, or, with <c>null</c>, of every org that can take a booking now. Across the
    /// sites a card that ends on «not bookable» helps nobody, so those houses are not offered; the exact rule is
    /// <see cref="Org.AcceptsDirectPayments"/>, applied to the rows read, and the two columns it reads are in the query as well so that the
    /// cut at <see cref="PublicSiteSearch.MaxPlatformHouses"/> does not spend itself on houses that would be dropped.
    /// </summary>
    private IQueryable<Property> PublishedHouses(Guid? orgId)
    {
        var query = db.Properties
            .AsNoTracking()
            .IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
            .Where(PublicListing.IsPublished)
            .OnBookingSites(db, configuration);

        return orgId is { } id
            ? query.Where(p => p.OrgId == id)
            : query.Where(p => p.Org.ConnectChargesEnabled && p.Org.StripeConnectedAccountId != null);
    }

    private async Task<IReadOnlyList<PublicStayHouse>> LoadHousesCoreAsync(Guid? orgId, CancellationToken cancellationToken)
    {
        var platform = orgId is null;
        var rows = await PublishedHouses(orgId)
            .OrderBy(p => p.Name)
            .ThenBy(p => p.Id)
            .Take(platform ? PublicSiteSearch.MaxPlatformHouses : PublicSiteSearch.MaxHouses)
            .Select(p => new HouseRow
            {
                OrgSlug = p.Org.Slug,
                OrgDisplayName = p.Org.DisplayName,
                OrgHostName = p.Org.HostName,
                OrgStripeConnectedAccountId = p.Org.StripeConnectedAccountId,
                OrgConnectChargesEnabled = p.Org.ConnectChargesEnabled,
                Currency = p.Currency,
                Timezone = p.Timezone,
                Country = p.Country,
                Id = p.Id,
                Slug = p.Slug,
                Name = p.Name,
                City = p.City,
                ComuneIstatCode = p.ComuneIstatCode,
                Latitude = p.Latitude,
                Longitude = p.Longitude,
                PhotoUrls = p.PhotoUrls,
                Bedrooms = p.Bedrooms,
                Bathrooms = p.Bathrooms,
                MaxGuests = p.MaxGuests,
                AreaSqm = p.AreaSqm,
                NightlyRate = p.NightlyRate,
                CleaningFee = p.CleaningFee,
                WeekendSurchargePercent = p.WeekendSurchargePercent,
                MinNights = p.MinNights,
                PetsPolicy = p.PetsPolicy,
                SmokingPolicy = p.SmokingPolicy,
                PartiesPolicy = p.PartiesPolicy,
                Amenities = p.Amenities,
                AreaKind = p.AreaKind,
                ChildrenWelcome = p.ChildrenWelcome,
                SiteProfileJson = p.SiteProfileJson,
                CatalogPolicy = p.CancellationPolicy,
                OverrideFullRefundHours = p.CancellationFullRefundHours,
                OverridePartialRefundHours = p.CancellationPartialRefundHours,
                OverridePartialRefundPercent = p.CancellationPartialRefundPercent,
                OverrideRefundType = p.CancellationRefundType,
            })
            .ToListAsync(cancellationToken);

        var houses = new List<PublicStayHouse>(rows.Count);
        foreach (var row in rows)
        {
            if (platform && !Org.AcceptsDirectPayments(row.OrgStripeConnectedAccountId, row.OrgConnectChargesEnabled))
                continue;

            var profile = SitePropertyProfileJson.ParseForPublicPage(row.SiteProfileJson);
            var tags = SitePropertyProfileRules.EffectiveTags(
                profile.Tags, SitePropertyProfileRules.DerivedTags(row.Amenities, row.AreaKind, row.PetsPolicy));
            var (latitude, longitude) = PublicPropertyPosition.Of(row.Latitude, row.Longitude, row.ComuneIstatCode);
            houses.Add(new PublicStayHouse(
                row.Id,
                row.Slug,
                row.Name,
                row.City,
                row.ComuneIstatCode,
                latitude,
                longitude,
                row.PhotoUrls.Take(5).ToList(),
                row.Bedrooms,
                row.Bathrooms,
                row.MaxGuests,
                row.AreaSqm,
                row.NightlyRate,
                row.CleaningFee,
                row.WeekendSurchargePercent,
                row.MinNights,
                row.PetsPolicy,
                row.SmokingPolicy,
                row.PartiesPolicy,
                row.Amenities,
                profile.Zone,
                tags,
                row.ChildrenWelcome,
                row.CatalogPolicy,
                new HostCancellationOverrides(
                    row.OverrideFullRefundHours, row.OverridePartialRefundHours, row.OverridePartialRefundPercent, row.OverrideRefundType),
                platform ? row.OrgSlug : null,
                platform ? HostNameOf(row) : null,
                string.IsNullOrWhiteSpace(row.Currency) ? PublicStayHouse.DefaultCurrency : row.Currency.Trim().ToUpperInvariant(),
                string.IsNullOrWhiteSpace(row.Country) ? PublicStayHouse.DefaultCountry : row.Country.Trim().ToUpperInvariant(),
                string.IsNullOrWhiteSpace(row.Timezone) ? PublicStayHouse.DefaultTimezone : row.Timezone.Trim()));
        }

        return houses;
    }

    private static string HostNameOf(HouseRow row) =>
        !string.IsNullOrWhiteSpace(row.OrgHostName) ? row.OrgHostName.Trim() : row.OrgDisplayName;

    private async Task<IReadOnlyDictionary<Guid, IReadOnlySet<DateOnly>>> LoadTakenAsync(
        IReadOnlyCollection<Guid> ids,
        DateOnly from,
        DateOnly to)
    {
        var result = new Dictionary<Guid, IReadOnlySet<DateOnly>>();
        if (ids.Count == 0 || to <= from)
            return result;

        var taken = await _occupancy.TakenNightsAsync(ids, ToStoredDate(from), ToStoredDate(to));
        foreach (var (id, nights) in taken)
            result[id] = nights.Select(DateOnly.FromDateTime).ToHashSet();

        return result;
    }

    /// <summary>
    /// The prices the hosts set for dates of <paramref name="from"/> (included) to <paramref name="to"/> (excluded): what the quote reads for one
    /// house (<see cref="IPricingAdapterService.GetAppliedNightlyPricesAsync"/>), for all of them. The seasonal prices the hosts confirmed are read
    /// in one query; the price a host wrote for a night in its calendar (<paramref name="rules"/>, NF-36) overrides it, by the same function
    /// (<see cref="DayRulePricing.HostPrices"/>), so a card and the quote of the same stay never disagree.
    /// </summary>
    private async Task<IReadOnlyDictionary<Guid, IReadOnlyDictionary<DateOnly, decimal>>> LoadHostPricesAsync(
        IReadOnlyCollection<Guid> ids,
        DateOnly from,
        DateOnly to,
        IReadOnlyDictionary<Guid, IReadOnlyDictionary<DateOnly, DayRuleValues>> rules,
        CancellationToken cancellationToken)
    {
        var result = new Dictionary<Guid, IReadOnlyDictionary<DateOnly, decimal>>();
        if (ids.Count == 0 || to <= from)
            return result;

        var rows = await db.SeasonalPriceSuggestions
            .AsNoTracking()
            .IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
            .Where(s => ids.Contains(s.PropertyId) && s.AppliedPrice != null && s.StayDate >= from && s.StayDate < to)
            .Select(s => new { s.PropertyId, s.StayDate, Price = s.AppliedPrice!.Value })
            .ToListAsync(cancellationToken);
        var seasonal = rows
            .GroupBy(row => row.PropertyId)
            .ToDictionary(group => group.Key, group => (IReadOnlyDictionary<DateOnly, decimal>)group.ToDictionary(row => row.StayDate, row => row.Price));

        foreach (var id in seasonal.Keys.Concat(rules.Keys).Distinct())
        {
            seasonal.TryGetValue(id, out var ofSeason);
            rules.TryGetValue(id, out var ofRules);
            var prices = DayRulePricing.HostPrices(ofSeason, ofRules);
            if (prices.Count > 0)
                result[id] = prices;
        }

        return result;
    }

    private async Task<IReadOnlyDictionary<Guid, IReadOnlyDictionary<DateOnly, DayRuleValues>>> LoadDayRulesAsync(
        IReadOnlyCollection<Guid> ids,
        DateOnly from,
        DateOnly toExclusive,
        CancellationToken cancellationToken)
    {
        if (ids.Count == 0 || toExclusive <= from)
            return new Dictionary<Guid, IReadOnlyDictionary<DateOnly, DayRuleValues>>();

        return await dayRules.GetRulesForSiteAsync(ids, from, toExclusive, cancellationToken);
    }

    private static int LongestMinimumStay(IReadOnlyDictionary<Guid, IReadOnlyDictionary<DateOnly, DayRuleValues>> rules) =>
        rules.Values.SelectMany(house => house.Values).Select(rule => rule.MinNights ?? 0).DefaultIfEmpty(0).Max();

    private async Task<IReadOnlyDictionary<Guid, PublicRatingSummary>> LoadRatingsAsync(
        Guid? orgId,
        IReadOnlyCollection<Guid> ids,
        CancellationToken cancellationToken)
    {
        var result = new Dictionary<Guid, PublicRatingSummary>();
        if (ids.Count == 0)
            return result;

        var reviews = db.Reviews
            .AsNoTracking()
            .IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
            .Where(r => r.Status != ReviewStatus.Removed && ids.Contains(r.PropertyId));
        if (orgId is { } id)
            reviews = reviews.Where(r => r.OrgId == id);

        var rows = await reviews
            .GroupBy(r => r.PropertyId)
            .Select(g => new { PropertyId = g.Key, Count = g.Count(), Sum = g.Sum(r => (long)r.Rating) })
            .ToListAsync(cancellationToken);
        foreach (var row in rows.Where(row => row.Count > 0))
            result[row.PropertyId] = new PublicRatingSummary(row.Count, ReviewRules.Average(row.Sum, row.Count));

        return result;
    }

    private static string CriteriaKey(PublicStaysCriteria c) => string.Join(
        '|',
        c.CheckIn?.DayNumber,
        c.CheckOut?.DayNumber,
        c.Adults,
        c.Children,
        c.Pets,
        c.Where?.Trim().ToLowerInvariant(),
        c.MinPrice?.ToString(CultureInfo.InvariantCulture),
        c.MaxPrice?.ToString(CultureInfo.InvariantCulture),
        c.Bedrooms,
        c.Bathrooms,
        c.MinSqm,
        string.Join(',', c.Amenities.Order(StringComparer.OrdinalIgnoreCase)).ToLowerInvariant(),
        string.Join(',', c.Rules.Order(StringComparer.OrdinalIgnoreCase)).ToLowerInvariant(),
        string.Join(',', c.Tags.Order(StringComparer.OrdinalIgnoreCase)).ToLowerInvariant(),
        c.Sort,
        c.Page,
        c.PageSize,
        string.Join(',', c.IgnoredValues));

    private static DateOnly Max(DateOnly a, DateOnly b) => a >= b ? a : b;

    private static DateTime ToStoredDate(DateOnly date) => date.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);

    private sealed class HouseRow
    {
        public string OrgSlug { get; init; } = string.Empty;
        public string OrgDisplayName { get; init; } = string.Empty;
        public string? OrgHostName { get; init; }
        public string? OrgStripeConnectedAccountId { get; init; }
        public bool OrgConnectChargesEnabled { get; init; }

        public string Currency { get; init; } = PublicStayHouse.DefaultCurrency;
        public string Country { get; init; } = PublicStayHouse.DefaultCountry;
        public string Timezone { get; init; } = PublicStayHouse.DefaultTimezone;

        public Guid Id { get; init; }
        public string? Slug { get; init; }
        public string Name { get; init; } = string.Empty;
        public string City { get; init; } = string.Empty;
        public string? ComuneIstatCode { get; init; }
        public decimal Latitude { get; init; }
        public decimal Longitude { get; init; }
        public List<string> PhotoUrls { get; init; } = [];
        public int Bedrooms { get; init; }
        public int Bathrooms { get; init; }
        public int MaxGuests { get; init; }
        public int? AreaSqm { get; init; }
        public decimal NightlyRate { get; init; }
        public decimal CleaningFee { get; init; }
        public decimal WeekendSurchargePercent { get; init; }
        public int? MinNights { get; init; }
        public PetsPolicy? PetsPolicy { get; init; }
        public SmokingPolicy? SmokingPolicy { get; init; }
        public PartiesPolicy? PartiesPolicy { get; init; }
        public List<PropertyAmenity> Amenities { get; init; } = [];
        public PropertyAreaKind? AreaKind { get; init; }
        public bool? ChildrenWelcome { get; init; }
        public string? SiteProfileJson { get; init; }

        public CancellationPolicy? CatalogPolicy { get; init; }
        public int? OverrideFullRefundHours { get; init; }
        public int? OverridePartialRefundHours { get; init; }
        public decimal? OverridePartialRefundPercent { get; init; }
        public HostCancellationRefundType OverrideRefundType { get; init; }
    }
}

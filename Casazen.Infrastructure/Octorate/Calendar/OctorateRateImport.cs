using System.Globalization;
using System.Text.Json;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.Octorate;

/// <summary>
/// Takes into CasaZen the prices and the minimum stays changed on Octorate for a listing CasaZen manages: the later change wins, as for the texts
/// (<see cref="OctorateListingAutoSync"/>). A night is taken only when Octorate now holds a value that differs both from what Octorate held at the
/// previous read and from what CasaZen would send for it: a value CasaZen itself sent is never taken back, and a value CasaZen changed and has not
/// sent yet is never overwritten by the old one still on Octorate. A taken value becomes the rule of that night, so the next send carries it.
/// </summary>
public sealed class OctorateRateImport(
    AppDbContext db,
    IPricingAdapterService pricing,
    IHostEnvironment hostEnvironment,
    TimeProvider timeProvider,
    ILogger<OctorateRateImport> logger)
{
    internal const string ImportUserId = "system:octorate-rate-import";

    private const string Tenant = AppDbContext.TenantQueryFilter;

    private const decimal PriceTolerance = 0.005m;

    public async Task<int> ImportAsync(Guid orgId, Guid propertyId, string productId, IReadOnlyList<OctorateCalendarDay> days, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(days);

        var managed = await OctorateListingAutoSync.ManagedTargetsAsync(db, OctorateEnvironments.Of(hostEnvironment), ct, orgId, propertyId);
        if (managed.Count == 0)
            return 0;

        var mapping = await db.OctorateListingMappings
            .IgnoreQueryFilters([Tenant])
            .FirstOrDefaultAsync(m => m.OrgId == orgId && m.PropertyId == propertyId && m.Status == OctorateMappingStatus.Confirmed, ct);
        var property = await db.Properties.IgnoreQueryFilters([Tenant]).AsNoTracking().FirstOrDefaultAsync(p => p.Id == propertyId && p.OrgId == orgId, ct);
        if (mapping is null || property is null)
            return 0;

        var read = days
            .Where(d => d.ProductId == productId && (d.Price is > 0m || d.MinStay is > 0))
            .GroupBy(d => d.Date)
            .ToDictionary(g => g.Key, g => new RateOfNight(g.First().Price is > 0m ? g.First().Price : null, g.First().MinStay is > 0 ? g.First().MinStay : null));
        var previous = Parse(mapping.OctorateRatesJson);
        mapping.OctorateRatesJson = Serialize(read);

        var changed = read
            .Where(entry => previous.TryGetValue(entry.Key, out var before) && !Same(before, entry.Value))
            .OrderBy(entry => entry.Key)
            .ToList();
        if (changed.Count == 0)
        {
            await db.SaveChangesAsync(ct);
            return 0;
        }

        var first = changed[0].Key;
        var last = changed[^1].Key;
        var hostPrices = await pricing.GetAppliedNightlyPricesAsync(propertyId, first, last.AddDays(1), ct);
        var rules = await db.PropertyDayRules
            .IgnoreQueryFilters([Tenant])
            .Where(r => r.OrgId == orgId && r.PropertyId == propertyId && r.StayDate >= first && r.StayDate <= last)
            .ToDictionaryAsync(r => r.StayDate, ct);

        var now = timeProvider.GetUtcNow().UtcDateTime;
        var taken = 0;
        foreach (var (night, value) in changed)
        {
            var before = previous[night];
            rules.TryGetValue(night, out var rule);
            var casaPrice = StayPricing.NightPrice(night, property.NightlyRate, property.WeekendSurchargePercent, hostPrices);
            var casaMinStay = DayRuleDefaults.MinNightsOf(rule is null ? null : new DayRuleValues(MinNights: rule.MinNights), property.MinNights);

            var price = value.Price is { } octoratePrice
                        && !SamePrice(before.Price, octoratePrice)
                        && !SamePrice(casaPrice, octoratePrice)
                        && octoratePrice is >= PropertyDayRule.MinPrice and <= PropertyDayRule.MaxPrice
                ? octoratePrice
                : (decimal?)null;
            var minStay = value.MinStay is { } octorateMinStay
                          && before.MinStay != octorateMinStay
                          && casaMinStay != octorateMinStay
                          && octorateMinStay is >= PropertyDayRule.MinStayNights and <= PropertyDayRule.MaxStayNights
                          && (rule?.MaxNights is null || rule.MaxNights >= octorateMinStay)
                ? octorateMinStay
                : (int?)null;
            if (price is null && minStay is null)
                continue;

            if (rule is null)
            {
                rule = new PropertyDayRule { OrgId = orgId, PropertyId = propertyId, StayDate = night, CreatedAt = now };
                db.PropertyDayRules.Add(rule);
                rules[night] = rule;
            }

            if (price is not null)
                rule.Price = decimal.Round(price.Value, 2, MidpointRounding.AwayFromZero);
            if (minStay is not null)
                rule.MinNights = minStay;
            rule.UpdatedAt = now;
            rule.UpdatedByUserId = ImportUserId;
            taken++;
        }

        await db.SaveChangesAsync(ct);
        if (taken > 0)
        {
            logger.LogInformation(
                "Octorate rates of property {PropertyId} of org {OrgId}: {Nights} nights changed on Octorate were taken into CasaZen ({From} to {To})",
                propertyId, orgId, taken, first, last);
        }

        return taken;
    }

    private static bool Same(RateOfNight a, RateOfNight b) =>
        a.MinStay == b.MinStay && (a.Price is null ? b.Price is null : b.Price is { } price && SamePrice(a.Price.Value, price));

    private static bool SamePrice(decimal? a, decimal b) => a is { } value && Math.Abs(value - b) < PriceTolerance;

    private static Dictionary<DateOnly, RateOfNight> Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return [];

        try
        {
            var stored = JsonSerializer.Deserialize<Dictionary<string, RateOfNight>>(json) ?? [];
            var nights = new Dictionary<DateOnly, RateOfNight>();
            foreach (var (date, value) in stored)
            {
                if (DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var night))
                    nights[night] = value;
            }

            return nights;
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static string Serialize(IReadOnlyDictionary<DateOnly, RateOfNight> nights) =>
        JsonSerializer.Serialize(nights
            .OrderBy(entry => entry.Key)
            .ToDictionary(entry => entry.Key.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), entry => entry.Value));

    internal sealed record RateOfNight(decimal? Price, int? MinStay);
}

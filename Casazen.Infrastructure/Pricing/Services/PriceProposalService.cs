using Casazen.Core.Authorization;
using Casazen.Core.Calendar.Contracts;
using Casazen.Core.Entities;
using Casazen.Core.Exceptions;
using Casazen.Core.Options;
using Casazen.Core.Pricing;
using Casazen.Core.Pricing.Contracts;
using Casazen.Core.Pricing.Services;
using Casazen.Core.Services;
using Casazen.Infrastructure.Calendar.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Properties.Services;
using Casazen.Infrastructure.Services;
using Microsoft.Extensions.Configuration;

namespace Casazen.Infrastructure.Pricing.Services;

/// <summary>
/// Prices are computed here, never by who asks: the configurator, the calendar and the price of the house are read again both for the proposal and before writing it. Writing goes
/// through the change of the calendar, the one of the page, which also tells the channel manager.
/// </summary>
public sealed class PriceProposalService(
    AppDbContext db,
    ICalendarChangeService changes,
    IPropertyDayRuleService dayRules,
    IPricingAdapterService configurator,
    IListingStatusService listings,
    IRevenueStrategyService strategy,
    IConfiguration configuration,
    TimeProvider clock) : IPriceProposalService
{
    private sealed record Reading(List<Property> Properties, List<PriceProposalHouse> Houses, RevenueLimits Limits);

    public async Task<PriceProposal> ProposeAsync(HostScope scope, PriceProposalRequest request, CancellationToken ct)
    {
        var (properties, houses, limits) = await ReadAsync(scope, request, ct);
        return new PriceProposal(await WithChannelsAsync(scope, properties, houses, request, ct), PriceProposalRules.MarkOf(houses)) { LeftOutFor = PriceProposalRules.LeftOutFor(houses, limits) };
    }

    public async Task<PriceApplyResult> ApplyAsync(HostScope scope, PriceProposalRequest request, string mark, string userId, CancellationToken ct)
    {
        var now = await ProposeAsync(scope, request, ct);
        var outcome = await new CalendarProposalWriter(db, changes).WriteAsync(
            scope,
            now.Mark,
            async () => PriceProposalRules.MarkOf((await ReadAsync(scope, request, ct)).Houses),
            mark,
            [.. now.Houses.SelectMany(house => PriceProposalRules.ChangesOf(house, request.Mode))],
            userId,
            ct);
        var movedMeanwhile = outcome == CalendarProposalOutcome.Changed && now.Mark.Is(mark);
        return new PriceApplyResult(outcome, movedMeanwhile ? await ProposeAsync(scope, request, ct) : now);
    }

    private async Task<Reading> ReadAsync(HostScope scope, PriceProposalRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(request);

        DayRuleRules.EnsureRange(request.From, request.To);
        var properties = await ShortRentHouses.NamedAsync(db, scope, request.PropertyIds, CalendarProposalLimits.MaxHouses, ct);
        if (request.Mode == PriceProposalMode.Suggested && !await CommercialModuleAccess.HasAsync(db, scope.OrgId, CommercialAddon.Pricing, configuration, ct))
            throw new DomainRuleException(PriceProposalErrors.ModuleMissing, "Forbidden");

        var limits = await strategy.GetLimitsAsync(scope.OrgId, ct);
        var toExclusive = request.To.AddDays(1);
        var taken = await new PublicOccupancyReader(db, configuration, clock)
            .TakenNightsAsync([.. properties.Select(property => property.Id)], Utc(request.From), Utc(toExclusive), ct);

        var houses = new List<PriceProposalHouse>(properties.Count);
        foreach (var property in properties)
        {
            var facts = new PriceFacts(
                new OctorateCalendarProperty(property.NightlyRate, property.WeekendSurchargePercent, property.MinNights),
                (await configurator.GetSuggestionsAsync(property.Id, ct)).Where(day => day.AppliedPrice is not null).ToDictionary(day => day.StayDate, day => day.AppliedPrice!.Value),
                await dayRules.GetRulesAsync(scope, property.Id, request.From, toExclusive, ct),
                taken.TryGetValue(property.Id, out var nights) ? nights.Select(DateOnly.FromDateTime).ToHashSet() : [],
                request.Mode == PriceProposalMode.Suggested ? await RulesOfAsync(property) : null)
            { PropertyId = property.Id, Limits = limits };
            houses.Add(new PriceProposalHouse(
                property.Id, property.Name, property.Currency, PriceProposalRules.NightsOf(request, DayRuleRules.TodayOf(property.Timezone, clock.GetUtcNow()), facts), [], RoomNotChosen: false));
        }

        if (houses.All(house => house.Nights.Count == 0))
            throw DayRuleRules.ProblemOf(DayRuleErrorCodes.InPast);

        return new Reading(properties, houses, limits);
    }

    private async Task<SeasonalPricingRules> RulesOfAsync(Property property)
    {
        if (await configurator.GetConfigAsync(property.Id) is not { IsEnabled: true } config)
            throw new DomainRuleException(PriceProposalErrors.ConfiguratorOff, "Forbidden");
        return property.NightlyRate > 0 ? SeasonalPricingRules.From(config) : throw new DomainRuleException(PriceProposalErrors.BasePriceMissing, "Forbidden");
    }

    private async Task<IReadOnlyList<PriceProposalHouse>> WithChannelsAsync(
        HostScope scope, List<Property> properties, List<PriceProposalHouse> houses, PriceProposalRequest request, CancellationToken ct)
    {
        var reach = await new CalendarChannelReader(db, changes, listings, configuration).OfAsync(
            scope, properties, id => PriceProposalRules.ChangesOf(houses.First(house => house.PropertyId == id), request.Mode).FirstOrDefault(), ct);
        return [.. houses.Select(house => house with { Channels = reach[house.PropertyId].Channels, RoomNotChosen = reach[house.PropertyId].RoomNotChosen })];
    }

    private static DateTime Utc(DateOnly day) => day.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
}

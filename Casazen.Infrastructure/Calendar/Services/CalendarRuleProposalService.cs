using Casazen.Core.Authorization;
using Casazen.Core.Calendar.Contracts;
using Casazen.Core.Calendar.Services;
using Casazen.Core.Entities;
using Casazen.Core.Pricing.Contracts;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Properties.Services;
using Casazen.Infrastructure.Services;
using Microsoft.Extensions.Configuration;

namespace Casazen.Infrastructure.Calendar.Services;

public sealed class CalendarRuleProposalService(
    AppDbContext db,
    ICalendarChangeService changes,
    IPropertyDayRuleService dayRules,
    IListingStatusService listings,
    IRevenueStrategyService strategy,
    IConfiguration configuration,
    TimeProvider clock) : ICalendarRuleProposalService
{
    public async Task<CalendarRuleProposal> ProposeAsync(HostScope scope, CalendarRuleRequest request, CancellationToken ct)
    {
        var (properties, houses) = await ReadAsync(scope, request, ct);
        var reach = await new CalendarChannelReader(db, changes, listings, configuration).OfAsync(
            scope, properties, id => CalendarRuleProposalRules.ChangesOf(houses.First(house => house.PropertyId == id), request).FirstOrDefault(), ct);
        return new CalendarRuleProposal([.. houses.Select(house => house with { Reach = reach[house.PropertyId] })], CalendarRuleProposalRules.MarkOf(houses));
    }

    public async Task<CalendarRuleApplyResult> ApplyAsync(HostScope scope, CalendarRuleRequest request, string mark, string userId, CancellationToken ct)
    {
        var now = await ProposeAsync(scope, request, ct);
        var outcome = await new CalendarProposalWriter(db, changes).WriteAsync(
            scope,
            now.Mark,
            async () => CalendarRuleProposalRules.MarkOf((await ReadAsync(scope, request, ct)).Houses),
            mark,
            [.. now.Houses.SelectMany(house => CalendarRuleProposalRules.ChangesOf(house, request))],
            userId,
            ct);
        var movedMeanwhile = outcome == CalendarProposalOutcome.Changed && now.Mark.Is(mark);
        return new CalendarRuleApplyResult(outcome, movedMeanwhile ? await ProposeAsync(scope, request, ct) : now);
    }

    private async Task<(List<Property> Properties, List<CalendarRuleHouse> Houses)> ReadAsync(HostScope scope, CalendarRuleRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(request);

        DayRuleRules.EnsureRange(request.From, request.To);
        var properties = await ShortRentHouses.NamedAsync(db, scope, request.PropertyIds, CalendarProposalLimits.MaxHouses, ct);
        var todays = properties.ToDictionary(property => property.Id, property => DayRuleRules.TodayOf(property.Timezone, clock.GetUtcNow()));
        if (request.To < todays.Values.Min())
            throw DayRuleRules.ProblemOf(DayRuleErrorCodes.InPast);

        // A gap is seen only with the nights around it, so those are read too.
        var (from, to) = request.Mode == CalendarRuleMode.FillGaps ? FreeStretchRules.Around(request.From, request.To, todays.Values.Min()) : (request.From, request.To);
        var toExclusive = to.AddDays(1);
        var taken = await new PublicOccupancyReader(db, configuration, clock).TakenNightsAsync([.. properties.Select(property => property.Id)], Utc(from), Utc(toExclusive), ct);

        var limits = await strategy.GetLimitsAsync(scope.OrgId, ct);
        var houses = new List<CalendarRuleHouse>(properties.Count);
        foreach (var property in properties)
        {
            var facts = new CalendarRuleFacts(
                property.MinNights,
                await dayRules.GetRulesAsync(scope, property.Id, from, toExclusive, ct),
                taken.TryGetValue(property.Id, out var nights) ? nights.Select(DateOnly.FromDateTime).ToHashSet() : [])
            { Limits = limits };
            houses.Add(new CalendarRuleHouse(property.Id, property.Name, CalendarRuleProposalRules.NightsOf(request, todays[property.Id], facts), CalendarChannelReach.None));
        }

        // The period is not over, so no night is left only when none falls on the days of the week asked: the calendar answers the same.
        if (houses.All(house => house.Nights.Count == 0))
            throw DayRuleRules.ProblemOf(DayRuleErrorCodes.NothingToChange);

        return (properties, houses);
    }

    private static DateTime Utc(DateOnly day) => day.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
}

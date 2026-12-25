using System.Data;
using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Options;
using Casazen.Core.Pricing;
using Casazen.Core.Pricing.Contracts;
using Casazen.Core.Pricing.Services;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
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
    IConfiguration configuration,
    TimeProvider clock) : IPriceProposalService
{
    private const string RevenueModule = "revenue";
    private const string Booking = "Booking.com";
    private const string Airbnb = "Airbnb";

    public async Task<PriceProposal> ProposeAsync(HostScope scope, PriceProposalRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(request);

        DayRuleRules.EnsureRange(request.From, request.To);
        var properties = await PropertiesAsync(scope, request.PropertyIds, ct);
        if (request.Mode == PriceProposalMode.Suggested && !await CommercialModuleAccess.HasAsync(db, scope.OrgId, RevenueModule, configuration, ct))
            throw new DomainRuleException(PriceProposalErrors.ModuleMissing, "Forbidden");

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
                request.Mode == PriceProposalMode.Suggested ? await RulesOfAsync(property) : null);
            houses.Add(new PriceProposalHouse(
                property.Id, property.Name, property.Currency, PriceProposalRules.NightsOf(request, DayRuleRules.TodayOf(property.Timezone, clock.GetUtcNow()), facts), [], RoomNotChosen: false));
        }

        if (houses.All(house => house.Nights.Count == 0))
            throw DayRuleRules.ProblemOf(DayRuleErrorCodes.InPast);

        return new PriceProposal(await WithChannelsAsync(scope, properties, houses, request, ct), PriceProposalRules.MarkOf(houses));
    }

    public async Task<PriceApplyResult> ApplyAsync(HostScope scope, PriceProposalRequest request, string mark, string userId, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(mark);
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);

        var now = await ProposeAsync(scope, request, ct);
        // The prices of now are those the proposal wanted: it was carried out, and doing it again would count a percentage twice.
        if (mark.EndsWith($"-{now.Mark.Before}", StringComparison.Ordinal))
            return new PriceApplyResult(PriceApplyOutcome.AlreadyApplied, now);
        if (!string.Equals(mark, now.Mark.ToString(), StringComparison.Ordinal))
            return new PriceApplyResult(PriceApplyOutcome.Changed, now);
        if (now.ChangedNights == 0)
            return new PriceApplyResult(PriceApplyOutcome.NothingToChange, now);

        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        foreach (var change in Together(now.Houses.SelectMany(house => PriceProposalRules.ChangesOf(house, request.Mode))))
            await changes.ApplyAsync(scope, change, userId, ct);
        await transaction.CommitAsync(ct);
        return new PriceApplyResult(PriceApplyOutcome.Applied, now);
    }

    // The same price on the same nights of more houses is one change of the calendar, as it is for a person.
    private static IEnumerable<CalendarChangeRequest> Together(IEnumerable<CalendarChangeRequest> all) => all
        .GroupBy(change => (change.From, change.To, Days: change.DaysOfWeek is null ? string.Empty : string.Join(',', change.DaysOfWeek.Order()), change.Patch))
        .Select(group => group.First() with { PropertyIds = [.. group.SelectMany(change => change.PropertyIds)] });

    private async Task<List<Property>> PropertiesAsync(HostScope scope, IReadOnlyList<Guid> asked, CancellationToken ct)
    {
        var ids = asked.Distinct().ToList();
        if (ids.Count is 0 or > PriceProposalRules.MaxHouses)
            throw new DomainRuleException(HostCalendarErrorCodes.TooManyProperties, HostCalendarErrorCodes.TooManyPropertiesMessageKey, PriceProposalRules.MaxHouses);

        var found = await db.Properties.AsNoTracking().Where(p => p.OrgId == scope.OrgId && ids.Contains(p.Id)).Where(PropertyRentalModeRules.IsShortRent).InScope(scope).ToListAsync(ct);
        return found.Count == ids.Count
            ? [.. ids.Select(id => found.First(property => property.Id == id))]
            : throw new NotFoundException("Property not found") { Code = ManualBlockErrorCodes.PropertyNotFound, MessageKey = ManualBlockErrorCodes.PropertyNotFoundMessageKey };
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
        var ids = houses.ConvertAll(house => house.PropertyId);
        var listed = (await listings.GetSummaryAsync(scope, ct)).Where(summary => ids.Contains(summary.PropertyId)).ToDictionary(summary => summary.PropertyId, summary => summary.Channels);
        var calendars = await db.PropertyICalFeeds.AsNoTracking().Where(feed => feed.OrgId == scope.OrgId && ids.Contains(feed.PropertyId)).Select(feed => new { feed.PropertyId, feed.Channel }).ToListAsync(ct);
        var connected = await CommercialModuleAccess.HasAsync(db, scope.OrgId, CommercialAddon.Channels, configuration, ct);

        var known = new List<PriceProposalHouse>(houses.Count);
        foreach (var (property, house) in properties.Zip(houses))
        {
            var (mirrored, roomNotChosen) = connected ? await ReachOfAsync(scope, house, request.Mode, ct) : (false, false);
            var receives = mirrored && !roomNotChosen;
            var byManager = listed.GetValueOrDefault(property.Id, []).Select(code => new PriceChannel(NameOf(code), PriceChannelWay.ChannelManager, receives)).ToList();
            if (mirrored && byManager.Count == 0)
                byManager.Add(new PriceChannel("channel manager", PriceChannelWay.ChannelManager, receives));

            known.Add(house with
            {
                RoomNotChosen = roomNotChosen,
                Channels =
                [
                    .. PublicListing.Includes(property) ? new[] { new PriceChannel("CasaZen", PriceChannelWay.Direct, Receives: true) } : [],
                    .. byManager,
                    .. calendars.Where(feed => feed.PropertyId == property.Id).Select(feed => NameOf(feed.Channel)).Distinct(StringComparer.OrdinalIgnoreCase)
                        .Where(name => !byManager.Exists(channel => string.Equals(channel.Name, name, StringComparison.OrdinalIgnoreCase)))
                        .Select(name => new PriceChannel(name, PriceChannelWay.CalendarOnly, Receives: false)),
                ],
            });
        }

        return known;
    }

    // Asked with the change that would really be made: the preview of the calendar is the one that knows whether the channel manager takes it.
    private async Task<(bool Mirrored, bool RoomNotChosen)> ReachOfAsync(HostScope scope, PriceProposalHouse house, PriceProposalMode mode, CancellationToken ct)
    {
        if (PriceProposalRules.ChangesOf(house, mode).FirstOrDefault() is not { } change)
            return (false, false);

        var preview = await changes.PreviewAsync(scope, change, ct);
        return (preview.Properties[0].Mirrored, preview.Warnings.Any(warning => warning.Code == CalendarPushErrorCodes.RoomNotChosenWarning));
    }

    // The codes of the channel manager carry the kind of the connection («booking_xml»): a person knows the portal.
    private static string NameOf(string code) =>
        code.StartsWith("booking", StringComparison.OrdinalIgnoreCase) ? Booking
        : code.StartsWith("airbnb", StringComparison.OrdinalIgnoreCase) ? Airbnb
        : code.StartsWith("homeaway", StringComparison.OrdinalIgnoreCase) ? "Vrbo"
        : code;

    private static string NameOf(ICalFeedChannel channel) => channel switch
    {
        ICalFeedChannel.BookingCom => Booking,
        ICalFeedChannel.Airbnb => Airbnb,
        _ => "iCal",
    };

    private static DateTime Utc(DateOnly day) => day.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
}

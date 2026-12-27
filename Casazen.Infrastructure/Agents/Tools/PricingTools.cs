using System.Globalization;
using System.Text.Json;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Exceptions;
using Casazen.Core.Pricing.Contracts;
using Casazen.Core.Services;

namespace Casazen.Infrastructure.Agents.Tools;

public static class PricingToolCodes
{
    public const string Proposed = "pricing.proposed";
    public const string NothingToChange = "pricing.nothing_to_change";
    public const string OnePriceForAll = "pricing.one_price_for_all_channels";
    public const string Changed = "pricing.changed";
    public const string Applied = "pricing.applied";
    public const string AlreadyApplied = "pricing.already_applied";
}

public sealed record PriceChangeInput(
    IReadOnlyList<Guid> PropertyIds, DateOnly From, DateOnly To, string How, decimal? Value, IReadOnlyList<string>? DaysOfWeek, decimal? NotBelow, decimal? NotAbove, bool? ReplaceWrittenByHand,
    string? OnlyForChannel, string? Proposal);

public static class PriceChangeSchemas
{
    private const string Fields =
        """
            "propertyIds": { "type": "array", "items": { "type": "string", "format": "uuid" }, "minItems": 1, "maxItems": 10 },
            "from": { "type": "string", "format": "date", "description": "The first night." },
            "to": { "type": "string", "format": "date", "description": "The last night, included. Up to 184 nights." },
            "how": {
              "type": "string",
              "enum": ["suggested", "percent", "price", "housePrice"],
              "description": "suggested: what the price configurator of the house says. percent: the price of today more or less «value» per cent. price: the price «value», only if a person said it. housePrice: back to the price of the house."
            },
            "value": { "type": "number", "minimum": -50, "maximum": 100000 },
            "daysOfWeek": { "type": "array", "items": { "type": "string", "enum": ["monday", "tuesday", "wednesday", "thursday", "friday", "saturday", "sunday"] }, "minItems": 1, "maxItems": 7, "description": "Only the nights that begin on these days." },
            "notBelow": { "type": "number", "minimum": 1 },
            "notAbove": { "type": "number", "minimum": 1 },
            "replaceWrittenByHand": { "type": "boolean", "description": "With suggested: also the prices a person wrote on the calendar. Only if the person asked for it." }
        """;

    public const string Propose =
        $$"""
        {
          "type": "object",
          "properties": {
        {{Fields}},
            "onlyForChannel": { "type": "string", "maxLength": 60, "description": "The portal, when the person wants a price that is different from the others only there." }
          },
          "required": ["propertyIds", "from", "to", "how"],
          "additionalProperties": false
        }
        """;

    public const string Apply =
        $$"""
        {
          "type": "object",
          "properties": {
        {{Fields}},
            "proposal": { "type": "string", "pattern": "^[a-p]{16}-[a-p]{16}$", "description": "The code pricing.propose gave for these same values." }
          },
          "required": ["propertyIds", "from", "to", "how", "proposal"],
          "additionalProperties": false
        }
        """;
}

public abstract class PriceTool : AgentTool<PriceChangeInput>
{
    // Shared among the houses: ten of them have to fit in what an agent can read of one answer, or the references of the amounts would be cut away.
    private const int MostPeriods = 16;

    protected static PriceProposalRequest? RequestOf(PriceChangeInput input)
    {
        ArgumentNullException.ThrowIfNull(input);

        PriceProposalMode? mode = input.How switch
        {
            "suggested" => PriceProposalMode.Suggested,
            "percent" when input.Value is >= -50 and <= 100 and not 0 => PriceProposalMode.Percent,
            "price" when input.Value is > 0 => PriceProposalMode.Set,
            "housePrice" => PriceProposalMode.Clear,
            _ => null,
        };
        return mode is not { } known || (input.NotBelow is { } least && input.NotAbove is { } most && least > most) || input.To.DayNumber - input.From.DayNumber >= Core.Pricing.Services.PriceProposalRules.MaxNights
            ? null
            : new PriceProposalRequest(input.PropertyIds, input.From, input.To, known)
            {
                Value = input.Value,
                DaysOfWeek = input.DaysOfWeek is { Count: > 0 } days ? days.Select(day => Enum.Parse<DayOfWeek>(day, ignoreCase: true)).ToHashSet() : null,
                NotBelow = input.NotBelow,
                NotAbove = input.NotAbove,
                ReplaceWrittenByHand = input.ReplaceWrittenByHand == true,
            };
    }

    protected static object OutputOf(PriceProposal proposal)
    {
        ArgumentNullException.ThrowIfNull(proposal);

        var cite = new Dictionary<string, string>(StringComparer.Ordinal);
        string Cite(string name, decimal price, string currency)
        {
            var reference = $"{proposal.Mark.After[..4]}.{name}";
            cite[reference] = AgentAmounts.Format(price, currency);
            return reference;
        }

        var most = Math.Max(1, MostPeriods / Math.Max(1, proposal.Houses.Count));
        var houses = proposal.Houses.Select((house, number) =>
        {
            var periods = PeriodsOf(house).ToList();
            return new
            {
                propertyId = house.PropertyId,
                name = house.Name,
                channels = ChannelsOf(house),
                roomNotChosenOnChannelManager = house.RoomNotChosen ? true : (bool?)null,
                changes = periods.Take(most).Select((period, index) => new
                {
                    from = period.From,
                    to = period.To,
                    nights = period.Nights,
                    before = Cite($"{number + 1}.{index + 1}.before", period.Before, house.Currency),
                    after = Cite($"{number + 1}.{index + 1}.after", period.After, house.Currency),
                    why = period.Why,
                }).ToList(),
                moreChanges = periods.Count > most ? periods.Count - most : (int?)null,
                nightsAlreadyTaken = house.Nights.Count(night => night is { Changes: true, Taken: true }),
                keptBecauseWrittenByHand = house.Nights.Count(night => night.Why == PriceReason.WrittenByHand),
            };
        }).ToList();
        return new { proposal = proposal.Mark.ToString(), changedNights = proposal.ChangedNights, onePriceForAllChannels = true, houses, cite };
    }

    protected static object ChannelsOf(PriceProposalHouse house) => house.Channels.Select(channel => new { name = channel.Name, receivesPrice = channel.Receives, way = channel.Way }).ToList();

    protected static Dictionary<string, string> Facts(PriceProposal proposal, PriceProposalRequest request)
    {
        ArgumentNullException.ThrowIfNull(proposal);
        ArgumentNullException.ThrowIfNull(request);

        var changed = proposal.Houses.SelectMany(house => house.Nights.Where(night => night.Changes).Select(night => (house.Currency, Night: night))).ToList();
        var facts = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["houses"] = string.Join(", ", proposal.Houses.Where(house => house.Nights.Any(night => night.Changes)).Select(house => house.Name)),
            ["from"] = Day(changed.Min(item => item.Night.Date)),
            ["to"] = Day(changed.Max(item => item.Night.Date)),
            ["nights"] = changed.Count.ToString(CultureInfo.InvariantCulture),
            ["before"] = Range(changed.Select(item => (item.Night.Before, item.Currency))),
            ["after"] = Range(changed.Select(item => (item.Night.After, item.Currency))),
        };
        if (proposal.Houses.SelectMany(house => house.Channels).Where(channel => channel.Receives).Select(channel => channel.Name).Distinct(StringComparer.OrdinalIgnoreCase).ToList() is { Count: > 0 } reached)
            facts["channels"] = string.Join(", ", reached);
        if (proposal.Houses.SelectMany(house => house.Channels).Where(channel => !channel.Receives).Select(channel => channel.Name).Distinct(StringComparer.OrdinalIgnoreCase).ToList() is { Count: > 0 } left)
            facts["byHand"] = string.Join(", ", left);
        return facts;
    }

    /// <summary>The suggestions of a house are off, or its base price is missing: only the person can change it, on the page of its prices.</summary>
    protected static AgentToolResult? SetRightByThePerson(DomainException refusal, PriceChangeInput input)
    {
        ArgumentNullException.ThrowIfNull(refusal);
        ArgumentNullException.ThrowIfNull(input);
        return refusal.Code is PriceProposalErrors.ConfiguratorOff or PriceProposalErrors.BasePriceMissing && input.PropertyIds is [var house]
            ? Refused(refusal.Code) with { Evidence = [new AgentEvidence(AgentEvidence.SetRightAt, $"/app/short-rent/properties/{house:D}/pricing")] }
            : null;
    }

    /// <summary>The page of the prices of the house, or the planner when there are more.</summary>
    protected static IReadOnlyList<AgentEvidence> Evidence(PriceProposal proposal)
    {
        ArgumentNullException.ThrowIfNull(proposal);
        return [new AgentEvidence("calendar", proposal.Houses is [var only] ? $"/app/short-rent/properties/{only.PropertyId:D}/pricing" : "/app/short-rent/calendar")];
    }

    protected static IEnumerable<(DateOnly From, DateOnly To, int Nights, decimal Before, decimal After, PriceReason Why)> PeriodsOf(PriceProposalHouse house)
    {
        ArgumentNullException.ThrowIfNull(house);

        (DateOnly From, DateOnly To, int Nights, decimal Before, decimal After, PriceReason Why)? open = null;
        foreach (var night in house.Nights.Where(night => night.Changes))
        {
            if (open is { } period && period.To.AddDays(1) == night.Date && period.Before == night.Before && period.After == night.After && period.Why == night.Why)
            {
                open = period with { To = night.Date, Nights = period.Nights + 1 };
                continue;
            }

            if (open is { } done)
                yield return done;
            open = (night.Date, night.Date, 1, night.Before, night.After, night.Why);
        }

        if (open is { } last)
            yield return last;
    }

    private static string Range(IEnumerable<(decimal Price, string Currency)> prices) => string.Join(
        ", ",
        prices.GroupBy(price => price.Currency, StringComparer.OrdinalIgnoreCase).Select(group => (Least: group.Min(price => price.Price), Most: group.Max(price => price.Price), group.Key) switch
        {
            var (least, most, currency) when least == most => AgentAmounts.Format(least, currency),
            var (least, most, currency) => $"{AgentAmounts.Format(least, currency)} – {AgentAmounts.Format(most, currency)}",
        }));

    private static string Day(DateOnly day) => day.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture);
}

public sealed class PricingProposeTool(IPriceProposalService prices, AgentToolReach reach) : PriceTool
{
    public const string Name = "pricing.propose";

    public override AgentToolDescriptor Descriptor { get; } = new(
        Name, 1, AgentToolEffect.Read, "property.read", null, PriceChangeSchemas.Propose, AgentConfirmation.Never,
        "The prices of some nights before and after a change. CasaZen has one price for a night, the same for every channel. It says which channels receive it by themselves and which have to be "
        + "updated by hand, and it writes nothing. Its «proposal» goes to pricing.apply, which asks the person for the yes: do not ask for it yourself.")
    {
        Prepares = new AgentToolPreparation(PricingApplyTool.Name, PricingToolCodes.Proposed, "proposal"),
    };

    protected override async Task<AgentToolResult> ExecuteAsync(PriceChangeInput input, AgentToolCall call, CancellationToken ct)
    {
        if (RequestOf(input) is not { } request)
            return Refused(AgentReasons.ToolInputInvalid);

        PriceProposal proposal;
        try
        {
            proposal = await prices.ProposeAsync((await reach.OfAsync(call, ct)).Host, request, ct);
        }
        catch (DomainRuleException refusal) when (SetRightByThePerson(refusal, input) is { } there)
        {
            return there;
        }

        // Said before any number: a proposal for one portal would change the price everywhere.
        if (!string.IsNullOrWhiteSpace(input.OnlyForChannel))
            return Refused(PricingToolCodes.OnePriceForAll, new { houses = proposal.Houses.Select(house => new { propertyId = house.PropertyId, name = house.Name, channels = ChannelsOf(house) }).ToList() });
        if (proposal.ChangedNights == 0)
            return Done(OutputOf(proposal), PricingToolCodes.NothingToChange);

        return Done(OutputOf(proposal), PricingToolCodes.Proposed) with
        {
            Confirmation = new AgentConfirmationRequest(PricingToolCodes.Proposed, null, null, Facts(proposal, request), null),
            Evidence = Evidence(proposal),
        };
    }
}

public sealed class PricingApplyTool(IPriceProposalService prices, AgentToolReach reach) : PriceTool
{
    public const string Name = "pricing.apply";

    public const string ProposalInput = "priceProposal";

    public const string CalendarChangeInput = "calendarChange";

    public override AgentToolDescriptor Descriptor { get; } = new(
        Name, 1, AgentToolEffect.SensitiveWrite, "property.write", null, PriceChangeSchemas.Apply, AgentConfirmation.Always,
        "Writes on the calendar a change seen with pricing.propose, with the same values and its «proposal». CasaZen shows it and asks the person for the yes when you call it. If the prices moved in the meantime nothing "
        + "is written and the answer has the new proposal.");

    protected override async Task<AgentToolResult> ExecuteAsync(PriceChangeInput input, AgentToolCall call, CancellationToken ct)
    {
        if (RequestOf(input) is not { } request || input.Proposal is not { } mark)
            return Refused(AgentReasons.ToolInputInvalid);

        var scope = (await reach.OfAsync(call, ct)).Host;
        if (call.DryRun)
        {
            PriceProposal now;
            try
            {
                now = await prices.ProposeAsync(scope, request, ct);
            }
            catch (DomainRuleException refusal) when (SetRightByThePerson(refusal, input) is { } there)
            {
                return there;
            }

            if (!string.Equals(now.Mark.ToString(), mark, StringComparison.Ordinal))
                return Refused(PricingToolCodes.Changed, OutputOf(now));
            if (now.ChangedNights == 0)
                return Refused(PricingToolCodes.NothingToChange, OutputOf(now));

            return new AgentToolResult(
                AgentStepOutcome.NeedsConfirmation, Name, AgentJson.ToElement(OutputOf(now)), new AgentConfirmationRequest(Name, null, null, Facts(now, request), null) { Input = SeenBy(now, request) });
        }

        var (outcome, proposal) = await prices.ApplyAsync(scope, request, mark, call.UserId, ct);
        return outcome switch
        {
            PriceApplyOutcome.Changed => Refused(PricingToolCodes.Changed, OutputOf(proposal)),
            PriceApplyOutcome.NothingToChange => Refused(PricingToolCodes.NothingToChange),
            PriceApplyOutcome.AlreadyApplied => Done(new { applied = true }, PricingToolCodes.AlreadyApplied) with { Evidence = Evidence(proposal) },
            _ => Done(new { applied = true, changedNights = proposal.ChangedNights, houses = proposal.Houses.Select(house => new { propertyId = house.PropertyId, channels = ChannelsOf(house) }).ToList() }, PricingToolCodes.Applied) with
            {
                Confirmation = new AgentConfirmationRequest(Name, null, null, Facts(proposal, request), null),
                Evidence = Evidence(proposal),
            },
        };
    }

    /// <summary>What the person looks at before the yes: the change of the calendar when it is one, night by night otherwise.</summary>
    private static AgentQuestionInput SeenBy(PriceProposal proposal, PriceProposalRequest request) => request.Mode is PriceProposalMode.Set or PriceProposalMode.Clear
        ? new AgentQuestionInput(CalendarChangeInput, AgentJson.ToElement(new
        {
            propertyIds = request.PropertyIds,
            from = request.From,
            to = request.To,
            daysOfWeek = request.DaysOfWeek?.Order().Select(day => day.ToString()).ToList(),
            price = new { action = request.Mode == PriceProposalMode.Set ? FieldPatchKind.Set.ToString() : FieldPatchKind.Clear.ToString(), value = request.Mode == PriceProposalMode.Set ? request.Value : null },
            minNights = Keep,
            maxNights = Keep,
            closedToArrival = Keep,
            closedToDeparture = Keep,
            closedToSale = Keep,
            minAdvanceDays = Keep,
            maxAdvanceDays = Keep,
        }))
        : new AgentQuestionInput(ProposalInput, AgentJson.ToElement(new
        {
            houses = proposal.Houses.Select(house => new
            {
                propertyId = house.PropertyId,
                name = house.Name,
                currency = house.Currency,
                channels = ChannelsOf(house),
                changes = PeriodsOf(house).Select(period => new { from = period.From, to = period.To, nights = period.Nights, before = period.Before, after = period.After, why = period.Why }).ToList(),
            }).ToList(),
        }));

    private static readonly object Keep = new { action = FieldPatchKind.Keep.ToString() };
}

using System.Globalization;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Calendar.Contracts;
using Casazen.Core.Calendar.Services;
using Casazen.Core.Pricing.Enums;
using Casazen.Infrastructure.Data;

namespace Casazen.Infrastructure.Agents.Tools;

public static class CalendarRuleToolCodes
{
    public const string Proposed = "calendar.rules_proposed";
    public const string NothingToChange = "calendar.rules_nothing_to_change";
    public const string NoGapsToFill = "calendar.rules_no_gaps_to_fill";
    public const string Changed = "calendar.rules_changed";
    public const string Applied = "calendar.rules_applied";
    public const string AlreadyApplied = "calendar.rules_already_applied";
    public const string HeldByStrategy = "calendar.rules_held_by_strategy";
}

public sealed record CalendarRuleInput(IReadOnlyList<Guid> PropertyIds, DateOnly From, DateOnly To, string How, int? Value, IReadOnlyList<string>? DaysOfWeek, string? Proposal);

public static class CalendarRuleSchemas
{
    private const string Houses = """
        "propertyIds": { "type": "array", "items": { "type": "string", "format": "uuid" }, "minItems": 1, "maxItems": 10 }
        """;

    private const string Hows = """["minNights", "houseMinNights", "fillGaps", "closeArrivals", "openArrivals", "closeDepartures", "openDepartures"]""";

    private const string Days = """{ "type": "string", "enum": ["monday", "tuesday", "wednesday", "thursday", "friday", "saturday", "sunday"] }""";

    public const string Propose =
        $$"""
        {
          "type": "object",
          "properties": {
            {{Houses}},
            "from": { "type": "string", "format": "date" },
            "to": { "type": "string", "format": "date", "description": "Included. Up to 184 nights." },
            "how": {
              "type": "string",
              "enum": {{Hows}},
              "description": "minNights: «value» nights, as a person said. houseMinNights: the minimum of the house. fillGaps: a free stretch shorter than its minimum stay gets one as long as itself."
            },
            "value": { "type": "integer", "minimum": 1, "maximum": 30, "description": "Only with minNights." },
            "daysOfWeek": { "type": "array", "items": {{Days}}, "minItems": 1, "maxItems": 7, "description": "Not with fillGaps." }
          },
          "required": ["propertyIds", "from", "to", "how"],
          "additionalProperties": false
        }
        """;

    // The values are the ones of the proposal: what each of them means is said once, where they are chosen.
    public const string Apply =
        $$"""
        {
          "type": "object",
          "properties": {
            {{Houses}},
            "from": { "type": "string", "format": "date" },
            "to": { "type": "string", "format": "date" },
            "how": { "type": "string", "enum": {{Hows}} },
            "value": { "type": "integer", "minimum": 1, "maximum": 30 },
            "daysOfWeek": { "type": "array", "items": {{Days}}, "minItems": 1, "maxItems": 7 },
            "proposal": { "type": "string", "pattern": "{{CalendarProposalMark.Pattern}}", "description": "The code calendar.propose_rules gave for these same values." }
          },
          "required": ["propertyIds", "from", "to", "how", "proposal"],
          "additionalProperties": false
        }
        """;
}

public abstract class CalendarRuleTool : AgentTool<CalendarRuleInput>
{
    // Shared among the houses: ten of them, each with its channels, have to fit in what an agent can read of one answer.
    private const int MostPeriods = 24;

    protected static CalendarRuleRequest? RequestOf(CalendarRuleInput input)
    {
        ArgumentNullException.ThrowIfNull(input);

        CalendarRuleMode? mode = input.How switch
        {
            "minNights" when input.Value is >= 1 and <= 30 => CalendarRuleMode.MinNights,
            "houseMinNights" => CalendarRuleMode.HouseMinNights,
            "fillGaps" when input.DaysOfWeek is not { Count: > 0 } => CalendarRuleMode.FillGaps,
            "closeArrivals" => CalendarRuleMode.CloseArrivals,
            "openArrivals" => CalendarRuleMode.OpenArrivals,
            "closeDepartures" => CalendarRuleMode.CloseDepartures,
            "openDepartures" => CalendarRuleMode.OpenDepartures,
            _ => null,
        };

        // A number that would be ignored is refused: whoever wrote it believes it does something.
        return mode is not { } known || (known != CalendarRuleMode.MinNights && input.Value is not null) || input.To.DayNumber - input.From.DayNumber >= CalendarProposalLimits.MaxNights
            ? null
            : new CalendarRuleRequest(input.PropertyIds, input.From, input.To, known)
            {
                DaysOfWeek = input.DaysOfWeek is { Count: > 0 } days ? days.Select(day => Enum.Parse<DayOfWeek>(day, ignoreCase: true)).ToHashSet() : null,
                MinNights = input.Value,
            };
    }

    protected static object OutputOf(CalendarRuleProposal proposal, CalendarRuleRequest request)
    {
        ArgumentNullException.ThrowIfNull(proposal);
        ArgumentNullException.ThrowIfNull(request);

        var most = Math.Max(1, MostPeriods / Math.Max(1, proposal.Houses.Count));
        return new
        {
            proposal = proposal.Mark.ToString(),
            changedNights = proposal.ChangedNights,
            what = WhatOf(request.Mode),
            houses = proposal.Houses.Select(house =>
            {
                var periods = CalendarChangePeriods.Runs(house.Nights.Where(night => night.Changes), night => night.Date, night => (night.Before, night.After));
                return new
                {
                    propertyId = house.PropertyId,
                    name = house.Name,
                    channels = ChannelsOf(house),
                    roomNotChosenOnChannelManager = house.Reach.RoomNotChosen ? true : (bool?)null,
                    changes = periods.Take(most).Select(period => new
                    {
                        from = period.From,
                        to = period.To,
                        nights = period.Nights,
                        before = ValueOf(request.Mode, period.Value.Before),
                        after = ValueOf(request.Mode, period.Value.After),
                    }).ToList(),
                    moreChanges = periods.Count > most ? periods.Count - most : (int?)null,
                    changedNights = house.Nights.Count(night => night.Changes),
                    nightsAlreadyTaken = house.Nights.Count(night => night is { Changes: true, Taken: true }) is > 0 and var taken ? taken : (int?)null,
                    limitedNights = RevenueStrategyFacts.Count(house.Nights.Select(night => night.Hold), RevenueHold.Limited),
                    leftOutNights = RevenueStrategyFacts.Count(house.Nights.Select(night => night.Hold), RevenueHold.LeftOut),
                };
            }).ToList(),
        };
    }

    // A house where nothing changes has nothing to send and nothing to repeat by hand: its channels would only be read as something left to do.
    protected static object? ChannelsOf(CalendarRuleHouse house)
    {
        ArgumentNullException.ThrowIfNull(house);
        return Changes(house) ? house.Reach.Channels.Select(channel => new { name = channel.Name, receivesRules = channel.Receives, way = channel.Way }).ToList() : null;
    }

    private static bool Changes(CalendarRuleHouse house) => house.Nights.Any(night => night.Changes);

    private protected static async Task<Dictionary<string, string>> FactsAsync(AppDbContext db, Guid orgId, CalendarRuleProposal proposal, CalendarRuleRequest request, CancellationToken ct)
    {
        var words = await RevenueWords.OfAsync(db, orgId, ct);
        var changing = proposal.Houses.Where(Changes).ToList();
        var changed = changing.SelectMany(house => house.Nights.Where(night => night.Changes)).ToList();
        var facts = CalendarProposalFacts.Of(changing.Select(house => house.Name), [.. changed.Select(night => night.Date)], changing.SelectMany(house => house.Reach.Channels));
        facts["before"] = Words(request.Mode, changed.Select(night => night.Before), words);
        facts["after"] = Words(request.Mode, changed.Select(night => night.After), words);
        RevenueStrategyFacts.AddTo(facts, proposal.Houses.SelectMany(house => house.Nights).Select(night => night.Hold).ToList(), []);

        // The gaps one by one: the person says yes to a minimum stay for each of them, and reads which they are.
        if (request.Mode == CalendarRuleMode.FillGaps)
        {
            var gaps = proposal.Houses
                .SelectMany(house => CalendarChangePeriods.Runs(house.Nights.Where(night => night.InFilledGap), night => night.Date, night => night.After.MinNights)
                    .Select(gap => (House: house.Name, gap.From, gap.To, Minimum: words.Minimum([gap.Value]))))
                .OrderBy(gap => gap.From)
                .ToList();
            var ofOneHouse = gaps.Select(gap => gap.House).Distinct(StringComparer.Ordinal).Count() == 1;
            facts["periods"] = RevenueWords.Listed([.. gaps.Select(gap => RevenueWords.Period(ofOneHouse ? null : gap.House, gap.From, gap.To, gap.Minimum))]);
        }

        return facts;
    }

    protected static IReadOnlyList<AgentEvidence> Evidence(CalendarRuleProposal proposal)
    {
        ArgumentNullException.ThrowIfNull(proposal);

        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        if (proposal.Houses is [var only])
            values["house"] = only.PropertyId.ToString("D");
        if (proposal.Houses.SelectMany(house => house.Nights).Where(night => night.Changes).Select(night => (DateOnly?)night.Date).Min() is { } first)
            values["from"] = first.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        return AgentPages.UrlOf(AgentPages.Find(AgentPages.Calendar)!, values) is { } page ? [new AgentEvidence(AgentPages.Calendar, page)] : [];
    }

    protected static string NothingToChangeOf(CalendarRuleProposal proposal, CalendarRuleRequest request)
    {
        ArgumentNullException.ThrowIfNull(proposal);
        ArgumentNullException.ThrowIfNull(request);
        if (proposal.IsHeld)
            return CalendarRuleToolCodes.HeldByStrategy;
        return request.Mode == CalendarRuleMode.FillGaps ? CalendarRuleToolCodes.NoGapsToFill : CalendarRuleToolCodes.NothingToChange;
    }

    private static string WhatOf(CalendarRuleMode mode) => mode switch
    {
        CalendarRuleMode.CloseArrivals or CalendarRuleMode.OpenArrivals => "arrivals",
        CalendarRuleMode.CloseDepartures or CalendarRuleMode.OpenDepartures => "departures",
        _ => "minNights",
    };

    private static object ValueOf(CalendarRuleMode mode, CalendarRuleState state) => WhatOf(mode) switch
    {
        "arrivals" => state.ArrivalsClosed ? "closed" : "open",
        "departures" => state.DeparturesClosed ? "closed" : "open",
        _ => state.MinNights,
    };

    private static string Words(CalendarRuleMode mode, IEnumerable<CalendarRuleState> states, RevenueWords words) => WhatOf(mode) switch
    {
        "arrivals" => words.Arrivals(states.First().ArrivalsClosed),
        "departures" => words.Departures(states.First().DeparturesClosed),
        _ => words.Minimum(states.Select(state => state.MinNights)),
    };
}

public sealed class CalendarProposeRulesTool(ICalendarRuleProposalService rules, AppDbContext db, AgentToolReach reach) : CalendarRuleTool
{
    public const string Name = "calendar.propose_rules";

    public override AgentToolDescriptor Descriptor { get; } = new(
        Name, 1, AgentToolEffect.Read, "property.read", null, CalendarRuleSchemas.Propose, AgentConfirmation.Never,
        "Prepares a change of minimum stay, arrivals or departures, also to fill gaps between stays. It writes nothing and says which channels to update by hand. Its «proposal» goes to "
        + "calendar.apply_rules, which asks for the yes.")
    {
        Prepares = new AgentToolPreparation(CalendarApplyRulesTool.Name, CalendarRuleToolCodes.Proposed, "proposal"),
    };

    protected override async Task<AgentToolResult> ExecuteAsync(CalendarRuleInput input, AgentToolCall call, CancellationToken ct)
    {
        if (RequestOf(input) is not { } request)
            return Refused(AgentReasons.ToolInputInvalid);

        var proposal = await rules.ProposeAsync((await reach.OfAsync(call, ct)).Host, request, ct);
        if (proposal.ChangedNights == 0)
            return Done(OutputOf(proposal, request), NothingToChangeOf(proposal, request));

        return Done(OutputOf(proposal, request), CalendarRuleToolCodes.Proposed) with
        {
            Confirmation = new AgentConfirmationRequest(CalendarRuleToolCodes.Proposed, null, null, await FactsAsync(db, call.OrgId, proposal, request, ct), null),
            Evidence = Evidence(proposal),
        };
    }
}

public sealed class CalendarApplyRulesTool(ICalendarRuleProposalService rules, AppDbContext db, AgentToolReach reach) : CalendarRuleTool
{
    public const string Name = "calendar.apply_rules";

    public const string FillGaps = $"{Name}_fill_gaps";

    public override AgentToolDescriptor Descriptor { get; } = new(
        Name, 1, AgentToolEffect.SensitiveWrite, "property.write", null, CalendarRuleSchemas.Apply, AgentConfirmation.Always,
        "Writes on the calendar the rules seen with calendar.propose_rules. It takes the same values and its «proposal», and CasaZen asks the person for the yes. If the calendar moved, "
        + "nothing is written and the answer has the new proposal.");

    protected override async Task<AgentToolResult> ExecuteAsync(CalendarRuleInput input, AgentToolCall call, CancellationToken ct)
    {
        if (RequestOf(input) is not { } request || input.Proposal is not { } mark)
            return Refused(AgentReasons.ToolInputInvalid);

        var scope = (await reach.OfAsync(call, ct)).Host;
        if (call.DryRun)
        {
            var now = await rules.ProposeAsync(scope, request, ct);
            // With something still to change it is the proposal of another change, for example of the closure that is now to be opened.
            if (!now.Mark.Is(mark))
                return now.ChangedNights == 0 && now.Mark.IsWhatWasWanted(mark) ? Refused(CalendarRuleToolCodes.AlreadyApplied) : Refused(CalendarRuleToolCodes.Changed, OutputOf(now, request));
            if (now.ChangedNights == 0)
                return Refused(NothingToChangeOf(now, request), OutputOf(now, request));

            return new AgentToolResult(AgentStepOutcome.NeedsConfirmation, Name, AgentJson.ToElement(OutputOf(now, request)), await QuestionAsync(now, request, call, ct));
        }

        var (outcome, proposal) = await rules.ApplyAsync(scope, request, mark, call.UserId, ct);
        return outcome switch
        {
            CalendarProposalOutcome.Changed => Refused(CalendarRuleToolCodes.Changed, OutputOf(proposal, request)),
            CalendarProposalOutcome.NothingToChange => Refused(NothingToChangeOf(proposal, request)),
            CalendarProposalOutcome.AlreadyApplied => Done(new { applied = true }, CalendarRuleToolCodes.AlreadyApplied) with { Evidence = Evidence(proposal) },
            _ => Done(
                new { applied = true, changedNights = proposal.ChangedNights, houses = proposal.Houses.Select(house => new { propertyId = house.PropertyId, channels = ChannelsOf(house) }).ToList() },
                CalendarRuleToolCodes.Applied) with
            {
                Confirmation = await QuestionAsync(proposal, request, call, ct),
                Evidence = Evidence(proposal),
            },
        };
    }

    // Filling the gaps has a question of its own: the person reads the stretches one by one, not a minimum stay before and after.
    private async Task<AgentConfirmationRequest> QuestionAsync(CalendarRuleProposal proposal, CalendarRuleRequest request, AgentToolCall call, CancellationToken ct) =>
        new(request.Mode == CalendarRuleMode.FillGaps ? FillGaps : Name, null, null, await FactsAsync(db, call.OrgId, proposal, request, ct), null);
}

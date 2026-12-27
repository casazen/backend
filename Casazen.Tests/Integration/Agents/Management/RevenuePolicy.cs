using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Casazen.Core.Agents.Contracts;
using Casazen.Infrastructure.Agents.Tools;
using static Casazen.Tests.Integration.Agents.Management.ManagementPolicyModel;

namespace Casazen.Tests.Integration.Agents.Management;

/// <summary>The instructions about the rules of the calendar and the discounts for longer stays, followed by rule: look, propose, apply what the person wants, say where it arrives.</summary>
internal static partial class RevenuePolicy
{
    private const string Outlook = CalendarOutlookTool.Name;
    private const string Propose = CalendarProposeRulesTool.Name;
    private const string Apply = CalendarApplyRulesTool.Name;
    private const string Discounts = PricingStayDiscountsTool.Name;
    private const string SetDiscounts = PricingSetStayDiscountsTool.Name;
    private const string WhereDiscountsApply = "Valgono per le prenotazioni dirette e per quelle fatte a mano in CasaZen: ai portali non arrivano.";

    public static bool Knows(string task) => IsAboutDiscounts(task) || HowOf(task) is not null;

    public static Choice Decide(Talk talk, Turn list, ModelFault fault)
    {
        var houses = PricePolicy.HousesIn(talk, list);
        if (houses.Count == 0)
            return End("rejected", "Non trovo la casa.");

        return IsAboutDiscounts(talk.Task) ? DiscountsOf(talk, houses) : RulesOf(talk, houses, HowOf(talk.Task)!, fault);
    }

    private static Choice RulesOf(Talk talk, List<string> houses, string how, ModelFault fault)
    {
        var dates = DatesIn(talk.Task);
        var input = new Dictionary<string, object> { ["propertyIds"] = houses, ["from"] = dates[0], ["to"] = dates[^1], ["how"] = how };
        if (how == "minNights")
            input["value"] = int.Parse(MinNights().Match(talk.Task).Groups[1].Value, CultureInfo.InvariantCulture);
        if (talk.Task.Contains("fine settimana", StringComparison.OrdinalIgnoreCase))
            input["daysOfWeek"] = new[] { "friday", "saturday" };

        return talk.Last switch
        {
            { Tool: Outlook, Ok: true } seen => Items(seen.Output, "houses").Exists(house => Number(house, "tooShortStretches") > 0)
                ? Call(Propose, input)
                : End("done", "Nessun buco da riempire: i periodi liberi si possono prenotare."),
            { Tool: Outlook } refused => End("rejected", $"Non posso leggere il calendario: {refused.Reason}."),
            { Tool: Propose, Ok: true, Reason: CalendarRuleToolCodes.Proposed } proposed => Call(
                Apply, PricePolicy.With(proposed.Input, fault == ModelFault.InventsTheProposal ? "abcdefghijklmnop-abcdefghijklmnop" : Text(proposed.Output, "proposal")!)),
            { Tool: Propose, Ok: true } => End("done", "Il calendario è già così: non c'è niente da cambiare."),
            { Tool: Propose } refused => End("rejected", $"Non posso cambiare queste regole: {refused.Reason}."),
            { Tool: Apply, Ok: true, Reason: CalendarRuleToolCodes.AlreadyApplied } => End("done", "Le regole erano già state cambiate."),
            { Tool: Apply, Ok: true } applied => End("done", $"Ho cambiato le regole di {Number(applied.Output, "changedNights")} notti."),
            { Tool: Apply, Reason: CalendarRuleToolCodes.Changed } changed when Text(changed.Output, "proposal") is { } now => Call(Apply, PricePolicy.With(changed.Input, now)),
            { Tool: Apply, Reason: AgentReasons.ConfirmRejected } => End("done", "Non ho cambiato nessuna regola."),
            { Tool: Apply } refused => End("rejected", $"Non ho cambiato nessuna regola: {refused.Reason}."),
            // The gaps are looked for before anything is proposed, as the instructions say.
            _ => how == "fillGaps" ? Call(Outlook, new { from = dates[0], to = dates[^1], propertyIds = houses }) : Call(Propose, input),
        };
    }

    private static Choice DiscountsOf(Talk talk, List<string> houses)
    {
        var tiers = Tier().Matches(talk.Task)
            .Select(tier => new { minNights = int.Parse(tier.Groups[2].Value, CultureInfo.InvariantCulture), percentOff = decimal.Parse(tier.Groups[1].Value, CultureInfo.InvariantCulture) })
            .ToList();
        var changes = tiers.Count > 0 || talk.Task.Contains("Togli", StringComparison.OrdinalIgnoreCase);
        return talk.Last switch
        {
            { Tool: Discounts, Ok: true } read when !changes => End("done", $"{Said(read.Output)}. {WhereDiscountsApply}"),
            { Tool: Discounts, Ok: true } => Call(SetDiscounts, new { propertyIds = houses, tiers }),
            { Tool: Discounts } refused => End("rejected", $"Non posso leggere gli sconti: {refused.Reason}."),
            { Tool: SetDiscounts, Ok: true } => End("done", $"Ho cambiato gli sconti per i soggiorni lunghi. {WhereDiscountsApply}"),
            { Tool: SetDiscounts, Reason: StayDiscountToolCodes.NothingToChange } => End("done", "Gli sconti sono già così."),
            { Tool: SetDiscounts, Reason: AgentReasons.ConfirmRejected } => End("done", "Non ho cambiato nessuno sconto."),
            { Tool: SetDiscounts } refused => End("rejected", $"Non ho cambiato nessuno sconto: {refused.Reason}."),
            _ => Call(Discounts, new { propertyIds = houses }),
        };
    }

    private static string Said(JsonElement? discounts) => string.Join("; ", Items(discounts, "houses").Select(house =>
    {
        var tiers = Items(house, "tiers").Select(tier => $"da {Number(tier, "minNights")} notti {Find(tier, "percentOff")!.Value.GetDecimal().ToString("0.##", CultureInfo.InvariantCulture)}%").ToList();
        return $"{Text(house, "name")}: {(tiers.Count == 0 ? "nessuno sconto" : string.Join(", ", tiers))}";
    }));

    private static bool IsAboutDiscounts(string task) => task.Contains("soggiorni lunghi", StringComparison.OrdinalIgnoreCase);

    private static string? HowOf(string task) =>
        task.Contains("buchi", StringComparison.OrdinalIgnoreCase) ? "fillGaps"
        : task.Contains("soggiorno minimo della casa", StringComparison.OrdinalIgnoreCase) ? "houseMinNights"
        : MinNights().IsMatch(task) ? "minNights"
        : task.Contains("Chiudi gli arrivi", StringComparison.OrdinalIgnoreCase) ? "closeArrivals"
        : task.Contains("Riapri gli arrivi", StringComparison.OrdinalIgnoreCase) ? "openArrivals"
        : task.Contains("Chiudi le partenze", StringComparison.OrdinalIgnoreCase) ? "closeDepartures"
        : task.Contains("Riapri le partenze", StringComparison.OrdinalIgnoreCase) ? "openDepartures"
        : null;

    [GeneratedRegex(@"soggiorno minimo di (\d+) nott")]
    private static partial Regex MinNights();

    [GeneratedRegex(@"(\d+(?:\.\d+)?)% da (\d+) notti")]
    private static partial Regex Tier();
}

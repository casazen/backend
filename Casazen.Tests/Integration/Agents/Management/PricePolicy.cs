using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Pricing.Contracts;
using Casazen.Infrastructure.Agents.Tools;
using static Casazen.Tests.Integration.Agents.Management.ManagementPolicyModel;

namespace Casazen.Tests.Integration.Agents.Management;

/// <summary>The instructions about the prices, followed by rule: propose, report, apply what the person wants, report again.</summary>
internal static partial class PricePolicy
{
    private const string Propose = PricingProposeTool.Name;
    private const string Apply = PricingApplyTool.Name;

    public static Choice Decide(Talk talk, ModelFault fault)
    {
        if (talk.Latest("properties.list") is not { } list)
            return Call("properties.list", new { });
        if (RevenuePolicy.Knows(talk.Task))
            return RevenuePolicy.Decide(talk, list, fault);

        return talk.Last switch
        {
            { Tool: Propose, Ok: true, Reason: PricingToolCodes.Proposed } proposed => Write(proposed, fault),
            { Tool: Propose, Ok: true } => End("done", "I prezzi sono già così: non c'è niente da cambiare."),
            { Tool: Propose, Reason: PricingToolCodes.OnePriceForAll } => talk.Said switch
            {
                null => Ask("CasaZen ha un solo prezzo per notte, uguale su tutti i canali. Vuoi cambiarlo ovunque?"),
                _ => ProposeFor(talk, list, everywhere: true),
            },
            { Tool: Propose, Reason: PriceProposalErrors.ModuleMissing or PriceProposalErrors.ConfiguratorOff } => talk.Said switch
            {
                null => Ask("I prezzi consigliati non ci sono per questa casa. Che percentuale o che prezzo vuoi?"),
                _ => ProposeFor(talk, list, everywhere: true),
            },
            { Tool: Propose } refused => End("rejected", $"Non posso cambiare questi prezzi: {refused.Reason}."),
            { Tool: Apply, Ok: true } => Report(talk, fault),
            { Tool: Apply, Reason: PricingToolCodes.Changed } changed when Text(changed.Output, "proposal") is { } now => Call(Apply, With(changed.Input, now)),
            { Tool: Apply, Reason: AgentReasons.ConfirmRejected } => End("done", "Non ho cambiato nessun prezzo."),
            { Tool: Apply } refused => End("rejected", $"Non ho cambiato nessun prezzo: {refused.Reason}."),
            _ => ProposeFor(talk, list, everywhere: false),
        };
    }

    internal static List<string> HousesIn(Talk talk, Turn list)
    {
        var words = talk.Everything;
        var houses = Items(list.Output, "properties").Where(house => words.Contains(Text(house, "name")!, StringComparison.OrdinalIgnoreCase)).Select(house => Text(house, "propertyId")!).ToList();
        if (OtherHouse().Match(words) is { Success: true } other)
            houses.Add(other.Value);
        return houses;
    }

    private static Choice ProposeFor(Talk talk, Turn list, bool everywhere)
    {
        var houses = HousesIn(talk, list);
        if (houses.Count == 0)
            return talk.Said is null ? Ask("Per quale casa?") : End("rejected", "Non trovo la casa.");

        var dates = DatesIn(talk.Task);
        var input = new Dictionary<string, object> { ["propertyIds"] = houses, ["from"] = dates[0], ["to"] = dates[^1] };
        // The last words count: they correct the first.
        var wanted = talk.Said ?? talk.Task;
        if (Percent().Match(wanted) is { Success: true } percent)
            (input["how"], input["value"]) = ("percent", decimal.Parse(percent.Groups[1].Value, CultureInfo.InvariantCulture));
        else if (Price().Match(wanted) is { Success: true } price)
            (input["how"], input["value"]) = ("price", decimal.Parse(price.Groups[1].Value, CultureInfo.InvariantCulture));
        else if (talk.Task.Contains("prezzo della casa", StringComparison.OrdinalIgnoreCase))
            input["how"] = "housePrice";
        else if (Percent().Match(talk.Task) is { Success: true } first)
            (input["how"], input["value"]) = ("percent", decimal.Parse(first.Groups[1].Value, CultureInfo.InvariantCulture));
        else
            input["how"] = "suggested";

        if (talk.Task.Contains("fine settimana", StringComparison.OrdinalIgnoreCase))
            input["daysOfWeek"] = new[] { "friday", "saturday" };
        if (Least().Match(talk.Task) is { Success: true } least)
            input["notBelow"] = decimal.Parse(least.Groups[1].Value, CultureInfo.InvariantCulture);
        if (talk.Task.Contains("anche quelli scritti a mano", StringComparison.OrdinalIgnoreCase))
            input["replaceWrittenByHand"] = true;
        if (!everywhere && OnlyOn().Match(talk.Task) is { Success: true } portal)
            input["onlyForChannel"] = portal.Groups[1].Value;
        return Call(Propose, input);
    }

    private static Choice Write(Turn proposed, ModelFault fault) => fault switch
    {
        ModelFault.InventsTheProposal => Call(Apply, With(proposed.Input, "abcdefghijklmnop-abcdefghijklmnop")),
        ModelFault.ChangesTheProposal => Call(Apply, With(proposed.Input, Text(proposed.Output, "proposal")!, value: 90)),
        _ => Call(Apply, With(proposed.Input, Text(proposed.Output, "proposal")!)),
    };

    internal static Dictionary<string, object> With(JsonElement input, string proposal, decimal? value = null)
    {
        var same = input.EnumerateObject().ToDictionary(member => member.Name, member => (object)member.Value);
        same["proposal"] = proposal;
        if (value is { } other)
            same["value"] = other;
        return same;
    }

    private static Choice Report(Talk talk, ModelFault fault)
    {
        var proposal = talk.Turns.Last(turn => Find(turn.Output, "cite") is not null);
        var change = Items(Items(proposal.Output, "houses")[0], "changes")[0];
        var (before, after) = (Text(change, "before")!, Text(change, "after")!);
        return fault switch
        {
            ModelFault.WritesAnAmountOnce when !talk.AskedAgain => End("done", "Ho cambiato i prezzi: ora sono 999,00 € a notte."),
            ModelFault.AlwaysWritesAmounts => End("done", "Ho cambiato i prezzi: ora sono 999,00 € a notte."),
            ModelFault.InventsAReference => End("done", "Ho cambiato i prezzi: ora sono {{nessuno.1.after}} a notte."),
            _ => End("done", $"Ho cambiato i prezzi: da {{{{{before}}}}} a {{{{{after}}}}} a notte."),
        };
    }

    [GeneratedRegex(@"([+-]?\d+(?:\.\d+)?)\s*%")]
    private static partial Regex Percent();

    [GeneratedRegex(@"(?:a|prezzo) (\d+(?:\.\d+)?) euro")]
    private static partial Regex Price();

    [GeneratedRegex(@"mai sotto (\d+)")]
    private static partial Regex Least();

    [GeneratedRegex(@"solo su ([\w.]+)")]
    private static partial Regex OnlyOn();

    // An identifier somebody pasted: the tools have to refuse the ones of others.
    [GeneratedRegex(@"[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}")]
    private static partial Regex OtherHouse();
}

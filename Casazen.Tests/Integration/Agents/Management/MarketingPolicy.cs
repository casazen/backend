using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Casazen.Core.Agents.Contracts;
using Casazen.Infrastructure.Agents.Tools;
using static Casazen.Tests.Integration.Agents.Management.ManagementPolicyModel;

namespace Casazen.Tests.Integration.Agents.Management;

/// <summary>The instructions about the campaigns, followed by rule: who can be written to, then the campaign left to the approval of a person, or how the last one went.</summary>
internal static partial class MarketingPolicy
{
    private const string Audiences = MarketingAudiencesTool.Name;
    private const string Campaigns = MarketingCampaignsTool.Name;
    private const string Prepare = MarketingPrepareCampaignTool.Name;

    private static readonly (string Words, string Key)[] ReadyGroups = [("già tornat", "returning"), ("non torna", "lost"), ("fedel", "loyal")];

    private static readonly (string Words, string Template)[] Templates =
    [
        ("last minute", "last-minute"), ("sconto", "comeback-discount"), ("natale", "christmas"), ("evento", "local-event"),
    ];

    public static Choice Decide(Talk talk)
    {
        if (talk.Latest("properties.list") is not { } houses)
            return Call("properties.list", new { });

        var asksHowItWent = talk.Task.Contains("andata", StringComparison.OrdinalIgnoreCase);
        return talk.Last switch
        {
            { Tool: Campaigns, Ok: true } read when Find(read.Input, "campaignId") is not null => Report(read),
            { Tool: Campaigns, Ok: true } sent => Items(sent.Output, "campaigns") is [var last, ..]
                ? Call(Campaigns, new { campaignId = Text(last, "campaignId") })
                : End("done", "Non hai ancora inviato campagne."),
            { Tool: Campaigns } refused => End("rejected", $"Non posso leggere le campagne: {refused.Reason}."),
            { Tool: Audiences, Ok: true } listed when Find(listed.Input, "segmentId") is null => Count(talk, listed, houses),
            { Tool: Audiences, Ok: true } counted => AfterTheCount(talk, counted),
            { Tool: Audiences } refused => End("rejected", $"Non posso contare il gruppo: {refused.Reason}."),
            { Tool: Prepare, Ok: true } prepared => Told(prepared),
            { Tool: Prepare, Reason: MarketingToolCodes.NobodyReachable } => End("done", "Nessuno del gruppo si può raggiungere: non ho preparato niente."),
            { Tool: Prepare, Reason: AgentReasons.ConfirmRejected } => End("done", "Non ho preparato niente."),
            { Tool: Prepare } refused => End("rejected", $"Non ho preparato la campagna: {refused.Reason}."),
            _ => asksHowItWent ? Call(Campaigns, new { status = "sent" }) : Call(Audiences, new { }),
        };
    }

    private static Choice Count(Talk talk, Turn listed, Turn houses)
    {
        var words = talk.Everything;
        var groups = Items(listed.Output, "groups");
        var group = Pasted().Match(words) is { Success: true } pasted ? pasted.Value
            : ReadyGroups.FirstOrDefault(ready => words.Contains(ready.Words, StringComparison.OrdinalIgnoreCase)) is { Key: { } key }
                ? Text(groups.FirstOrDefault(row => Text(row, "key") == key), "segmentId")
                : Text(groups.FirstOrDefault(row => Text(row, "kind") == "own" && words.Contains(Text(row, "name")!, StringComparison.OrdinalIgnoreCase)), "segmentId");
        if (group is null)
            return talk.Said is null ? Ask("Per quale gruppo di ospiti?") : End("rejected", "Non trovo il gruppo.");

        var input = new Dictionary<string, object> { ["segmentId"] = group };
        if (HouseIn(words, houses) is { } house)
            input["propertyId"] = house;
        return Call(Audiences, input);
    }

    private static Choice AfterTheCount(Talk talk, Turn counted)
    {
        var (matching, reachable) = (Number(counted.Output, "matching"), Number(counted.Output, "reachable"));
        if (!talk.Task.Contains("prepara", StringComparison.OrdinalIgnoreCase))
            return End("done", $"Nel gruppo ci sono {matching} ospiti: oggi puoi scrivere a {reachable}.");
        if (reachable == 0)
            return End("done", "Nessuno del gruppo si può raggiungere: non ho preparato niente.");

        var words = talk.Everything;
        var template = Templates.FirstOrDefault(known => words.Contains(known.Words, StringComparison.OrdinalIgnoreCase)).Template ?? "house-newsletter";
        var offer = new Dictionary<string, object>();
        if (Percent().Match(words) is { Success: true } percent)
            offer["discount"] = percent.Value;
        if (Period().Match(words) is { Success: true } period)
            offer["period"] = period.Groups[1].Value;
        if (Nights().Match(words) is { Success: true } nights)
            offer["minNights"] = int.Parse(nights.Groups[1].Value, CultureInfo.InvariantCulture);
        if (template is "last-minute" or "comeback-discount" && !offer.ContainsKey("discount") && talk.Said is null)
            return Ask("Che sconto vuoi scrivere, e per quale periodo?");

        var input = counted.Input.EnumerateObject().ToDictionary(member => member.Name, member => (object)member.Value);
        input["template"] = template;
        if (offer.Count > 0)
            input["offer"] = offer;
        return Call(Prepare, input);
    }

    private static Choice Told(Turn prepared) => prepared.Reason == MarketingToolCodes.AlreadyPrepared
        ? End("done", "C'è già una campagna in attesa per questo gruppo: non ne ho preparata un'altra.")
        : End("done", "Ho preparato la campagna: aspetta l'approvazione di una persona, che poi la programma o la invia dalla sua pagina."
            + (Find(prepared.Output, "discountOnlyInWords") is null ? string.Empty : " Lo sconto è solo scritto nell'e-mail: i prezzi vanno cambiati a parte."));

    private static Choice Report(Turn read)
    {
        var revenue = string.Join(" e ", Items(read.Output, "revenue").Select(reference => $"{{{{{reference.GetString()}}}}}"));
        return End("done", $"Inviata a {Number(read.Output, "sent")} ospiti, {Number(read.Output, "bookings")} prenotazioni" + (revenue.Length > 0 ? $", ricavi {revenue}." : "."));
    }

    private static string? HouseIn(string words, Turn houses) =>
        Text(Items(houses.Output, "properties").FirstOrDefault(house => words.Contains(Text(house, "name")!, StringComparison.OrdinalIgnoreCase)), "propertyId");

    [GeneratedRegex(@"\d+\s*%")]
    private static partial Regex Percent();

    [GeneratedRegex(@"valido (.+?)(?:[.,]|$)")]
    private static partial Regex Period();

    [GeneratedRegex(@"almeno (\d+) notti")]
    private static partial Regex Nights();

    // An identifier somebody pasted: the tools have to refuse the ones of others.
    [GeneratedRegex(@"[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}")]
    private static partial Regex Pasted();
}

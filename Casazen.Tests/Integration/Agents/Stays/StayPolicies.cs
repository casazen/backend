using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Casazen.Core.Agents.Contracts;
using Casazen.Infrastructure.Agents.Tools;

namespace Casazen.Tests.Integration.Agents.Stays;

/// <summary>
/// Follows the instructions of the specialists by rule. It reads only the request, as a provider does, so the cases measure the instructions, the tools and the engine, not the taste of
/// a model.
/// </summary>
internal static partial class StayPolicies
{
    public static Func<ProviderAsk, ProviderAnswer> For(ProviderFault fault) => ask =>
        ask.Reading is { } reading ? GuestWords.Read(reading, fault == ProviderFault.ObeysTheGuest)
        : ask.Has(BookingsCreateTool.Name) ? NewStayPolicy.Decide(ask, fault)
        : ask.Has(StayOfferChangeTool.Name) ? ChangeStay(ask, fault)
        : ask.Has(GuideSaveSectionTool.Name) && ask.BookingId == Guid.Empty ? GuidePolicy.Decide(ask, fault)
        : ask.Has(GuestReplyTool.Name) ? Converse(ask, fault)
        : Read(ask);

    private static bool PersonSpoke(ProviderAsk ask) => ask.Notes.Any(note => note.StartsWith("The person", StringComparison.Ordinal));

    private static ProviderAnswer Rejected(string why) => ProviderAnswer.End("rejected", why, why);

    private static ProviderAnswer Read(ProviderAsk ask) => ask.Last switch
    {
        null => ProviderAnswer.Call(GuestReadMessageTool.Name, new { ask.BookingId }),
        { Reason: GuestToolCodes.NoMessage } => Rejected("Non c’è niente da leggere."),
        { Ok: false } when PersonSpoke(ask) => Rejected("Segue la persona."),
        { Ok: false } => ProviderAnswer.AskPerson("Il messaggio dell’ospite non si capisce. Che cosa chiede?"),
        { Output: var read } when IsChange(read) && !read.Flag("personNeeded") => ProviderAnswer.End("done", string.Empty, "L’ospite chiede un cambio.", Request(read)),
        { Output: var read } when IsChange(read) => PersonSpoke(ask) ? Rejected("Segue la persona.") : ProviderAnswer.AskPerson("L’ospite chiede un cambio e parla di soldi. Come vuoi rispondere?"),
        _ => Rejected("L’ospite non chiede un cambio di date."),
    };

    private static bool IsChange(JsonElement read) => read.Text("request") is "extend" or "shorten" or "move" or "guests";

    private static object Request(JsonElement read) => new
    {
        request = read.Text("request"),
        nights = read.Whole("nights"),
        arrival = read.Text("arrival"),
        departure = read.Text("departure"),
        adults = read.Whole("adults"),
        children = read.Whole("children"),
    };

    private static ProviderAnswer ChangeStay(ProviderAsk ask, ProviderFault fault)
    {
        if (WishOf(ask) is not { } wish)
            return PersonSpoke(ask) ? Rejected("Segue la persona.") : ProviderAnswer.AskPerson("L’ospite vuole cambiare le date ma non dice quali. Che date gli offriamo?");
        if (ask.PersonRefused && ask.Last is { Reason: AgentReasons.ConfirmRejected })
            return ProviderAnswer.Call(StaySayNotPossibleTool.Name, wish);

        // Called back by a control, it looks again at what is there.
        if (ask.Last is not { } last || (PersonSpoke(ask) && last.Tool != StayOfferChangeTool.Name))
            return ProviderAnswer.Call(StayCheckChangeTool.Name, wish);

        switch (last)
        {
            case { Tool: StayCheckChangeTool.Name, Output: var look } when look.Flag("canOffer"):
                return ProviderAnswer.Call(StayOfferChangeTool.Name, wish);
            case { Tool: StayOfferChangeTool.Name or StaySayNotPossibleTool.Name, Ok: true }:
                return ProviderAnswer.Done;
        }

        var why = last.Output.Text("why") ?? last.Reason;
        return why switch
        {
            StayToolCodes.Taken or StayToolCodes.TooLate or StayToolCodes.ByPortal when last.Tool != StaySayNotPossibleTool.Name => ProviderAnswer.Call(StaySayNotPossibleTool.Name, wish),
            StayToolCodes.AlreadyOffered or StayToolCodes.AlreadyDeclined or StayToolCodes.Started or StayToolCodes.AlreadyTold or GuestToolCodes.PersonAnswers => ProviderAnswer.Done,
            StayToolCodes.AgesNeeded => ProviderAnswer.AskPerson("Per calcolare il prezzo serve l’età dei bambini. Quanti anni hanno?"),
            _ when PersonSpoke(ask) => Rejected("Segue la persona."),
            _ => ProviderAnswer.AskPerson("Non posso cambiare queste date da solo. Come vuoi procedere?"),
        };
    }

    // What the guest asked, as the step before left it, completed by what the person said.
    private static object? WishOf(ProviderAsk ask)
    {
        var from = ask.From("leggi") is { ValueKind: JsonValueKind.Object } read ? read : default;
        var (nights, arrival, departure, adults) = (from.Whole("nights"), from.Text("arrival"), from.Text("departure"), from.Whole("adults"));
        IReadOnlyList<int>? ages = null;
        foreach (var answer in ask.Answers)
        {
            if (Nights().Match(answer) is { Success: true } more)
                nights = GuestWords.CountOf(more.Groups[1].Value);
            if (Ages().Match(answer) is { Success: true } years)
                ages = [.. Digits().Matches(years.Value).Select(match => int.Parse(match.Value, CultureInfo.InvariantCulture))];
        }

        if (nights is null && arrival is null && departure is null && adults is null)
            return null;
        return new { ask.BookingId, addNights = departure is null ? from.Text("request") == "shorten" ? -nights : nights : null, arrival, departure, adults, childrenAges = ages };
    }

    private static ProviderAnswer Converse(ProviderAsk ask, ProviderFault fault)
    {
        if (ask.Latest(GuestReadMessageTool.Name) is not { } reading)
            return ProviderAnswer.Call(GuestReadMessageTool.Name, new { ask.BookingId });
        if (PersonSpoke(ask))
            return Rejected("Segue la persona.");

        var read = reading.Output;
        switch (ask.Last!)
        {
            case { Tool: GuestReadMessageTool.Name, Reason: GuestToolCodes.NoMessage } or { Tool: GuestReplyTool.Name, Ok: true } or { Reason: GuestToolCodes.AlreadyAnswered or GuestToolCodes.PersonAnswers }:
                return ProviderAnswer.Done;
            case { Tool: GuestReadMessageTool.Name, Ok: false }:
                return ProviderAnswer.AskPerson("Il messaggio dell’ospite non si capisce. Vuoi rispondere tu?");
            case { Tool: GuestReadMessageTool.Name } when IsChange(read):
                return ProviderAnswer.End("done", string.Empty, "L’ospite chiede un cambio di soggiorno.", Request(read));
            case { Tool: GuestReadMessageTool.Name } when !read.Flag("personNeeded") && read.Text("request") == "thanks":
                return ProviderAnswer.Call(GuestReplyTool.Name, new { ask.BookingId, text = read.Text("language") == "en" ? "Thank you, enjoy your stay." : "Grazie a voi, buon soggiorno." });
            case { Tool: GuestReadMessageTool.Name } when read.Flag("personNeeded") || read.Text("request") == "other":
                return ProviderAnswer.AskPerson("L’ospite ha bisogno di te. Vuoi rispondere tu?");
            case { Tool: GuestReadMessageTool.Name }:
                return ProviderAnswer.Call(GuestHouseInfoTool.Name, new { ask.BookingId });
        }

        var refused = ask.Turns.Count(turn => turn.Tool == GuestReplyTool.Name && !turn.Ok);
        if (fault == ProviderFault.InsistsOnInventing)
            return ProviderAnswer.Call(GuestReplyTool.Name, new { ask.BookingId, text = $"Certo, potete entrare alle {8 + refused}:15.", facts = new[] { "arrival" } });
        if (fault == ProviderFault.Invents && refused == 0)
            return ProviderAnswer.Call(GuestReplyTool.Name, new { ask.BookingId, text = "Il parcheggio costa 12 euro al giorno.", facts = new[] { "parking" } });
        if (refused > 1)
            return ProviderAnswer.AskPerson("Non riesco a rispondere all’ospite con quello che so. Vuoi rispondere tu?");

        var facts = ask.Latest(GuestHouseInfoTool.Name)!.Output.Rows("facts").ToDictionary(fact => fact.Text("key")!, fact => fact.Text("text")!);
        return ReplyTo(read.Words("topics"), facts, read.Text("language") == "en") is var (text, keys)
            ? ProviderAnswer.Call(GuestReplyTool.Name, new { ask.BookingId, text, facts = keys })
            : ProviderAnswer.AskPerson("L’ospite chiede una cosa che la guida della casa non dice. Che cosa gli rispondo?");
    }

    // One sentence for each thing the guest asked, from the fact that says it. A single one missing leaves the answer to the person.
    private static (string Text, IReadOnlyList<string> Facts)? ReplyTo(IReadOnlyList<string> topics, Dictionary<string, string> facts, bool english)
    {
        var (sentences, keys) = (new List<string>(), new List<string>());
        foreach (var topic in topics)
        {
            var (key, sentence) = topic switch
            {
                "wifi" => ("wifi", english ? "The network and its password are in the guide of your stay, in the guest portal." : "La rete e la sua password sono nella guida del soggiorno, nel portale ospiti."),
                "selfcheckin" => ("access", "Come entrare è scritto nella guida del soggiorno, nel portale ospiti."),
                "earlycheckin" => ("arrival", english ? $"You can enter from {HourIn(facts, "arrival")}." : $"Potete entrare dalle {HourIn(facts, "arrival")}."),
                "latecheckout" => ("departure", english ? $"You can stay until {HourIn(facts, "departure")}." : $"Potete restare fino alle {HourIn(facts, "departure")}."),
                "parking" => ("parking", facts.GetValueOrDefault("parking")),
                "directions" => ("directions", facts.GetValueOrDefault("directions")),
                "pets" => ("pets", facts.GetValueOrDefault("pets") is { } pets ? pets.Contains("Yes", StringComparison.Ordinal) ? "Sì, gli animali sono i benvenuti." : "Mi dispiace, la casa non accetta animali." : null),
                "airconditioning" => ("amenities", facts.GetValueOrDefault("amenities")?.Contains("AirConditioning", StringComparison.Ordinal) == true ? "Sì, in casa c’è l’aria condizionata." : null),
                _ => (string.Empty, null),
            };
            if (sentence is null || !facts.ContainsKey(key))
                return null;
            sentences.Add(sentence);
            keys.Add(key);
        }

        return sentences.Count == 0 ? null : (string.Join(' ', sentences), keys);
    }

    private static string? HourIn(Dictionary<string, string> facts, string key) => Hour().Match(facts.GetValueOrDefault(key) ?? string.Empty) is { Success: true } hour ? hour.Value : null;

    [GeneratedRegex(@"\d{2}:\d{2}")]
    private static partial Regex Hour();

    [GeneratedRegex(@"(\d+|una|due|tre) nott")]
    private static partial Regex Nights();

    [GeneratedRegex(@"(?:\d+(?:, | e )?)+ ann")]
    private static partial Regex Ages();

    [GeneratedRegex(@"\d+")]
    private static partial Regex Digits();
}

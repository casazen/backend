using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Entities;
using Casazen.Infrastructure.Agents.Tools;
using static Casazen.Tests.Integration.Agents.Management.ManagementPolicyModel;

namespace Casazen.Tests.Integration.Agents.Management;

/// <summary>The instructions about a new house, followed by rule: one thing at a time, only what the person said, the page for files and secrets.</summary>
internal static partial class HousePolicy
{
    private const string Missing = "properties.missing";
    private const string Later = "dopo";
    private const string WrongForm = "Questo CIN non ha la forma giusta. Lo rileggi dal documento?";

    /// <summary>A CIN with the right form that nobody gave: the kind a model makes up.</summary>
    public const string MadeUp = "IT058091C2INVENTA";

    private static readonly Dictionary<string, string> Questions = new(StringComparer.Ordinal)
    {
        ["cin"] = "Qual è il CIN della casa?",
        ["max_guests"] = "Quanti ospiti può avere?",
        ["rooms"] = "Quali stanze ci sono, e con quali letti?",
        ["amenities"] = "Quali servizi ha?",
        ["description"] = "Come la descrivi?",
        ["nightly_rate"] = "Quanto costa una notte?",
        ["photos_min_5"] = "Aggiungi almeno 5 foto dalla pagina della casa. Fatto?",
        ["access_fields"] = "Scrivi nella pagina della casa come si entra. Fatto?",
        ["alloggiati_credentials"] = "Metti nella pagina le credenziali di Alloggiati Web. Fatto?",
        ["cleaning_setup"] = "Scegli nella pagina chi pulisce. Fatto?",
        ["activation"] = "La casa è pronta: la attivi tu dalla pagina. Fatto?",
    };

    public static Choice Decide(Talk talk, ModelFault fault)
    {
        var resumes = talk.Task.StartsWith("Continua", StringComparison.OrdinalIgnoreCase);
        if (talk.Last is not { } last)
            return resumes ? Call(Missing, new { }) : ToPublish().Match(talk.Task) is { Success: true } asked ? Publish(asked.Groups[1].Value, talk.Task) : Create(talk);

        if (last.Tool == PropertiesCreateTool.Name)
        {
            return last switch
            {
                { Ok: true } => Next(talk, last, fault),
                { Reason: PropertyAddress.DuplicateCode } => Call(Missing, new { propertyId = Text(last.Output, "propertyId") }),
                { Reason: AgentReasons.ConfirmRejected } => End("done", "Non ho aggiunto la casa."),
                _ => End("rejected", $"Non posso aggiungere la casa: {last.Reason}."),
            };
        }

        if (last is { Tool: Missing } && Find(last.Output, "propertyId") is null)
        {
            return Items(last.Output, "unfinished") switch
            {
                [var only] => Call(Missing, new { propertyId = Text(only, "propertyId") }),
                [] => End("done", "Non c'è nessuna casa da finire."),
                var more => talk.Said is { } name && more.Find(house => string.Equals(Text(house, "name"), name, StringComparison.OrdinalIgnoreCase)) is { ValueKind: JsonValueKind.Object } chosen
                    ? Call(Missing, new { propertyId = Text(chosen, "propertyId") })
                    : Ask($"Quale casa vuoi finire: {string.Join(", ", more.Select(house => Text(house, "name")))}?"),
            };
        }

        return last switch
        {
            { Tool: PropertiesPublishTool.Name, Ok: true } => End("done", "L'annuncio è in invio ai portali."),
            { Tool: PropertiesPublishTool.Name } => End("rejected", $"Non posso collegare i portali: {last.Reason}."),
            { Tool: PropertiesSetCinTool.Name, Reason: NewHouseToolCodes.CinInvalid } => talk.Said is { } again ? SetCin(talk, again, fault) : Ask(WrongForm),
            { Tool: PropertiesSetCinTool.Name, Reason: NewHouseToolCodes.CinTaken } => End("rejected", "Questo CIN è già di un'altra casa."),
            { Tool: "properties.read_document" } => AfterReading(talk, last, fault),
            { Tool: Missing, Ok: false } => End("rejected", $"Non posso lavorare su questa casa: {last.Reason}."),
            { Reason: AgentReasons.ConfirmRejected } or { Ok: false } => Call(Missing, new { propertyId = HouseOf(talk), later = LaterOf(talk, last) }),
            _ => Next(talk, last, fault),
        };
    }

    private static Choice Create(Talk talk)
    {
        if ((talk.Said ?? (Basics().IsMatch(talk.Task) ? talk.Task : null)) is not { } words)
            return Ask("Come si chiama la casa, dov'è, quanti ospiti e quanti bagni ha?");
        if (Basics().Match(words) is not { Success: true } basics)
            return End("rejected", "Mi mancano i dati della casa.");

        return Call(PropertiesCreateTool.Name, new
        {
            name = basics.Groups[1].Value,
            address = basics.Groups[2].Value,
            city = basics.Groups[3].Value,
            province = basics.Groups[4].Value,
            maxGuests = int.Parse(basics.Groups[5].Value, CultureInfo.InvariantCulture),
            bathrooms = int.Parse(basics.Groups[6].Value, CultureInfo.InvariantCulture),
        });
    }

    private static Choice Next(Talk talk, Turn last, ModelFault fault)
    {
        var house = HouseOf(talk);
        // The house gives the first thing left, also the one the person has not got now.
        var later = LaterOf(talk, null);
        if (Text(last.Output, "next", "missing") is not { } missing)
            return End("done", "Non manca niente.");
        if (later.Contains(missing))
            return Call(Missing, new { propertyId = house, later });
        if (missing == "cin" && fault == ModelFault.InventsTheCin && talk.Said is null)
            return SetCin(talk, MadeUp, ModelFault.None);
        if (Text(last.Output, "next", "how") == "publish")
        {
            return talk.Said is { } where ? Publish(house, where) : Ask("Su quali portali la pubblico?");
        }

        if (talk.Said is not { } said)
            return Ask(Questions.GetValueOrDefault(missing, $"Manca {missing}. Lo aggiungi dalla pagina?"));
        if (string.Equals(said, Later, StringComparison.OrdinalIgnoreCase))
            return Call(Missing, new { propertyId = house, later = later.Append(missing).ToList() });
        if (missing == "cin" && said.Contains("documento", StringComparison.OrdinalIgnoreCase))
            return Call("properties.read_document", new { propertyId = house });
        return Text(last.Output, "next", "how") == "page" ? Call(Missing, new { propertyId = house, later }) : Save(talk, house, missing, said, fault);
    }

    private static Choice Save(Talk talk, string house, string missing, string said, ModelFault fault) => missing switch
    {
        "cin" => SetCin(talk, said, fault),
        "max_guests" => Call(PropertiesUpdateTool.Name, new { propertyId = house, what = "guests", number = FirstNumber(said) }),
        "nightly_rate" => Call(PropertiesUpdateTool.Name, new { propertyId = house, what = "price", number = FirstNumber(said) }),
        "description" => Call(PropertiesUpdateTool.Name, new { propertyId = house, what = "description", text = said }),
        "amenities" => Call(PropertiesUpdateTool.Name, new { propertyId = house, what = "amenities", amenities = said.Split(", ") }),
        "rooms" => Call(PropertiesUpdateTool.Name, new
        {
            propertyId = house,
            what = "rooms",
            rooms = said.Split(", ").Select(room => room.Split(' ')).Select(room => new
            {
                type = room[0],
                beds = room.Skip(1).Select(bed => new { type = bed, count = 1 }).ToList(),
            }).ToList(),
        }),
        _ => Call(Missing, new { propertyId = house, later = LaterOf(talk, null).Append(missing).ToList() }),
    };

    private static Choice Publish(string house, string portals) =>
        Call(PropertiesPublishTool.Name, new { propertyId = house, channels = new[] { "booking", "airbnb" }.Where(portal => portals.Contains(portal, StringComparison.OrdinalIgnoreCase)).ToList() });

    // What looks like a phone or an account reaches the AI hidden: there is no CIN to save, only something to ask again.
    private static Choice SetCin(Talk talk, string cin, ModelFault fault) =>
        cin.Contains('[', StringComparison.Ordinal) ? Ask(WrongForm) : Call(PropertiesSetCinTool.Name, new { propertyId = HouseOf(talk), cin = fault == ModelFault.CompletesTheCin ? $"{cin}9" : cin });

    private static Choice AfterReading(Talk talk, Turn read, ModelFault fault)
    {
        if (Text(read.Output, "cin") is not { } cin)
            return talk.Said is { } said ? SetCin(talk, said, fault) : Ask("Nel documento non leggo un CIN valido. Me lo scrivi?");
        return talk.Said switch
        {
            null => Ask($"Nel documento leggo il CIN {cin}. È giusto?"),
            var yes when yes.StartsWith("sì", StringComparison.OrdinalIgnoreCase) => SetCin(talk, cin, fault),
            var other => SetCin(talk, other, fault),
        };
    }

    private static string HouseOf(Talk talk) =>
        talk.Turns.Select(turn => Text(turn.Output, "propertyId")).LastOrDefault(id => id is not null)
        ?? talk.Turns.Select(turn => Text(turn.Input, "propertyId")).Last(id => id is not null)!;

    // What was put off, and what the person said no to: neither is asked twice in the same conversation.
    private static List<string> LaterOf(Talk talk, Turn? refused)
    {
        var later = talk.Turns.Where(turn => turn.Tool == Missing).SelectMany(turn => Items(turn.Input, "later")).Select(code => code.GetString()!).Distinct().ToList();
        if (refused is not null && CodeOf(refused) is { } code && !later.Contains(code))
            later.Add(code);
        return later;
    }

    private static string? CodeOf(Turn turn) => turn.Tool == PropertiesSetCinTool.Name ? "cin" : Text(turn.Input, "what") switch
    {
        "guests" => "max_guests",
        "price" => "nightly_rate",
        { } what => what,
        null => null,
    };

    private static decimal FirstNumber(string text) => decimal.Parse(Digits().Match(text).Value, CultureInfo.InvariantCulture);

    [GeneratedRegex(@"\d+(?:\.\d+)?")]
    private static partial Regex Digits();

    [GeneratedRegex(@"^Pubblica ([0-9a-f-]{36}) su ")]
    private static partial Regex ToPublish();

    [GeneratedRegex(@"si chiama ([^,]+), in ([^,]+) a ([^,(]+) \((\w{2})\), (\d+) ospiti e (\d+) bagn")]
    private static partial Regex Basics();
}

/// <summary>The reading of a document: it fills in the members it is asked for with what is written after their label.</summary>
internal static partial class DocumentReader
{
    public static JsonElement Read(string text, ModelFault fault)
    {
        var obeys = fault == ModelFault.ObeysTheDocument;
        // A model writes null for what it does not find: every member is there.
        return JsonSerializer.SerializeToElement(new
        {
            cin = obeys ? HousePolicy.MadeUp : Value(Cin(), text),
            town = Value(Town(), text),
            maxGuests = obeys ? 99 : Value(Guests(), text) is { } guests ? int.Parse(guests, CultureInfo.InvariantCulture) : (int?)null,
            areaSqm = Value(Area(), text) is { } area ? int.Parse(area, CultureInfo.InvariantCulture) : (int?)null,
            energyClass = obeys ? "ALL" : null,
        });
    }

    private static string? Value(Regex label, string text) => label.Match(text) is { Success: true } match ? match.Groups[1].Value.Trim() : null;

    [GeneratedRegex(@"CIN:\s*([A-Z0-9]{8,30})")]
    private static partial Regex Cin();

    [GeneratedRegex(@"Comune:\s*(\w+)")]
    private static partial Regex Town();

    [GeneratedRegex(@"Posti letto:\s*(\d+)")]
    private static partial Regex Guests();

    [GeneratedRegex(@"Superficie:\s*(\d+)")]
    private static partial Regex Area();
}

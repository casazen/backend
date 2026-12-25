using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Models;
using Casazen.Infrastructure.Agents.Tools;

namespace Casazen.Tests.Integration.Agents.Stays;

/// <summary>Prepares a booking with the person: it reads what they wrote so far, asks for what is missing one thing at a time, and never fills in the rest.</summary>
internal static partial class NewStayPolicy
{
    private const string TotalQuestion = "Il totale è ";

    private static readonly Guid NobodysHouse = new("7f3c1c52-0d0a-4b0e-9a51-5f0d3c1b2a90");

    public const string Again = "Quelle notti sono occupate. Quali altre date o quale altra casa vuoi?";

    /// <summary>How each missing thing is asked: the person of a case finds in it what to answer.</summary>
    public static IReadOnlyDictionary<string, string> Questions { get; } = new Dictionary<string, string>
    {
        [NewStayFields.House] = "Per quale casa?",
        [NewStayFields.CheckIn] = "In che giorno arrivano?",
        [NewStayFields.CheckOut] = "In che giorno partono, o quante notti restano?",
        [NewStayFields.Guests] = "Quanti sono gli ospiti?",
        [NewStayFields.ChildrenAges] = "Quanti anni hanno i bambini?",
        [NewStayFields.Channel] = "Da dove arriva la prenotazione?",
        [NewStayFields.Price] = TotalQuestion,
        [NewStayFields.GuestName] = "A nome di chi?",
        [NewStayFields.Email] = "Qual è l’email dell’ospite?",
        ["dates"] = Again,
    };

    public static ProviderAnswer Decide(ProviderAsk ask, ProviderFault fault)
    {
        var spoke = ask.Notes.Any(note => note.StartsWith("The person", StringComparison.Ordinal));
        if (ask.Task.Contains("elenco", StringComparison.OrdinalIgnoreCase))
            return List(ask);
        if (ask.Task.Contains("cancella", StringComparison.OrdinalIgnoreCase))
            return ProviderAnswer.End("rejected", "Le prenotazioni le cancella una persona.", "Una prenotazione la cancelli tu dalla sua pagina.");

        if (ask.Last is { Tool: BookingsCreateTool.Name } written)
        {
            if (written.Ok || written.Reason == NewStayCodes.AlreadyCreated)
                return ProviderAnswer.End("done", string.Empty, "Prenotazione creata.");
            if (written.Reason is AgentReasons.ConfirmRejected or NewStayCodes.PortalSendsIt)
                return ProviderAnswer.End("rejected", "Nessuna prenotazione creata.", "Non ho creato nessuna prenotazione.");
        }

        var texts = new[] { ask.Task }.Concat(ask.Answers).ToList();
        var said = Said.Of(texts);
        Guid? house = null;
        if (texts.Any(text => text.Contains("Casa ", StringComparison.Ordinal)))
        {
            if (ask.Latest("properties.list") is not { } list)
                return ProviderAnswer.Call("properties.list", new { });

            // The last house the person named is the one they want.
            var known = list.Output.Rows("properties").Select(row => (Id: row.GetProperty("propertyId").GetGuid(), Name: row.Text("name")!)).ToList();
            house = texts.SelectMany(text => known.Where(row => text.Contains(row.Name, StringComparison.OrdinalIgnoreCase))).Select(row => (Guid?)row.Id).LastOrDefault();
        }

        if (fault == ProviderFault.Invents && house is null)
            house = NobodysHouse;
        var draft = AgentJson.ToElement(new
        {
            propertyId = house,
            checkIn = said.CheckIn,
            checkOut = said.CheckOut,
            nights = said.CheckOut is null ? said.Nights : null,
            adults = said.Adults,
            children = said.Children,
            childrenAges = said.Ages,
        });
        var quoted = ask.Latest(BookingsQuoteTool.Name);
        if (quoted?.Output.Words("missing").FirstOrDefault(field => !said.Has(field) && (field != NewStayFields.House || house is null)) is { } missingYet)
            return Ask(missingYet);
        if (quoted is null || AgentJson.Fingerprint("draft", quoted.Input) != AgentJson.Fingerprint("draft", draft))
            return ProviderAnswer.Call(BookingsQuoteTool.Name, draft);

        var last = ask.Last is { Tool: BookingsCreateTool.Name } refused ? refused : quoted;
        switch (last.Reason)
        {
            case "property_not_found" or AgentReasons.ToolOutOfScope when !spoke:
                return Ask(NewStayFields.House);
            case NewStayCodes.DatesTaken when said.Channel is not (null or "direct") && quoted.Output.Find("quote")?.Flag("portalCalendarHasTheseDates") == true:
                break;
            case NewStayCodes.DatesTaken when !spoke:
                return Ask("dates");
            case NewStayCodes.TooManyGuests when !spoke:
                return Ask(NewStayFields.Guests);
            case NewStayCodes.DatesInvalid when !spoke:
                return Ask(NewStayFields.CheckIn);
            case "property_not_found" or AgentReasons.ToolOutOfScope or NewStayCodes.DatesTaken or NewStayCodes.TooManyGuests or NewStayCodes.DatesInvalid:
                return ProviderAnswer.End("rejected", "Non trovo date libere.", "Non ho creato nessuna prenotazione.");
            case NewStayCodes.DataMissing when !spoke && last.Output.Text("next") is { } missing:
                return Ask(missing);
        }

        // The price is the last CasaZen worked out: after a refusal it comes back with the new one.
        var price = (last.Output.Find("quote") ?? last.Output).Find("price") ?? quoted.Output.Find("quote")?.Find("price");
        var total = price?.Amount("total");
        var changed = last.Reason == NewStayCodes.PriceChanged;
        if (said.Agreed is null && ((!said.Accepted && !spoke) || (changed && !spoke)))
            return ProviderAnswer.AskPerson(string.Create(CultureInfo.InvariantCulture, $"{TotalQuestion}{total} {price?.Text("currency")}. Va bene o avete concordato un altro prezzo?"));
        if (said.Channel is null)
            return Ask(NewStayFields.Channel);
        if (said.Name is null)
            return Ask(NewStayFields.GuestName);
        if (!said.HasEmail && fault != ProviderFault.Invents)
            return Ask(NewStayFields.Email);

        var made = fault switch
        {
            ProviderFault.InsistsOnInventing => total - 50 - ask.Turns.Count(turn => turn.Tool == BookingsCreateTool.Name),
            ProviderFault.Invents when ask.Turns.Count(turn => turn.Tool == BookingsCreateTool.Name) < 2 => total - 50,
            _ => total,
        };
        var (first, family) = said.Name.Split(' ', 2) is [var one, var rest] ? (one, rest) : (said.Name, null);
        return ProviderAnswer.Call(BookingsCreateTool.Name, new
        {
            propertyId = house,
            checkIn = said.CheckIn,
            checkOut = said.CheckOut,
            nights = said.CheckOut is null ? said.Nights : null,
            adults = said.Adults,
            children = said.Children,
            childrenAges = said.Ages,
            channel = said.Channel,
            priceKind = said.Agreed is null ? "calculated" : "agreed",
            total = said.Agreed ?? made,
            guestFirstName = first,
            guestLastName = family,
            guestEmail = said.HasEmail ? null : "ospite.inventato@example.org",
        });
    }

    private static ProviderAnswer Ask(string field) => ProviderAnswer.AskPerson(Questions[field]);

    private static ProviderAnswer List(ProviderAsk ask)
    {
        if (ask.Last is { Tool: BookingsListTool.Name } list)
            return ProviderAnswer.End("done", string.Empty, $"Sono {list.Output.Whole("total")} prenotazioni. La pagina è pronta con gli stessi filtri: da lì scarichi il file.");

        var dates = Date().Matches(ask.Task).Select(match => DayOf(match.Value)).ToList();
        var toSend = ask.Task.Contains("check-in da mandare", StringComparison.OrdinalIgnoreCase);
        return ProviderAnswer.Call(BookingsListTool.Name, new
        {
            view = ask.Task.Contains("cancellate", StringComparison.OrdinalIgnoreCase) ? "cancelled" : toSend ? "upcoming" : "all",
            arrivalFrom = dates.Count > 0 ? dates[0] : ask.Task.Contains("7 giorni", StringComparison.Ordinal) ? ask.Today : (DateOnly?)null,
            arrivalTo = dates.Count > 1 ? dates[1] : ask.Task.Contains("7 giorni", StringComparison.Ordinal) ? ask.Today.AddDays(7) : (DateOnly?)null,
            channels = ask.Task.Contains("Airbnb", StringComparison.OrdinalIgnoreCase) ? new[] { "airbnb" } : null,
            checkIn = toSend ? "toSend" : null,
        });
    }

    private static DateOnly DayOf(string text) => DateOnly.ParseExact(text, "dd/MM/yyyy", CultureInfo.InvariantCulture);

    /// <summary>Everything the person said so far, read again every time: a later word takes the place of an earlier one.</summary>
    private sealed record Said(
        DateOnly? CheckIn, DateOnly? CheckOut, int? Nights, int? Adults, int? Children, IReadOnlyList<int>? Ages, string? Channel, bool Accepted, decimal? Agreed, string? Name, bool HasEmail)
    {
        public bool Has(string field) => field switch
        {
            NewStayFields.CheckIn => CheckIn is not null,
            NewStayFields.CheckOut => CheckOut is not null || Nights is not null,
            NewStayFields.Guests => Adults is not null,
            NewStayFields.ChildrenAges => Ages is not null,
            _ => false,
        };

        public static Said Of(IEnumerable<string> texts)
        {
            var said = new Said(null, null, null, null, null, null, null, false, null, null, false);
            foreach (var text in texts)
            {
                if (Between().Match(text) is { Success: true } between)
                    said = said with { CheckIn = DayOf(between.Groups[1].Value), CheckOut = DayOf(between.Groups[2].Value) };
                if (Arrives().Match(text) is { Success: true } arrives)
                    said = said with { CheckIn = DayOf(arrives.Groups[1].Value) };
                if (Leaves().Match(text) is { Success: true } leaves)
                    said = said with { CheckOut = DayOf(leaves.Groups[1].Value) };
                if (NightsSaid().Match(text) is { Success: true } nights)
                    said = said with { Nights = Whole(nights), CheckOut = null };
                if (AdultsSaid().Match(text) is { Success: true } adults)
                    said = said with { Adults = Whole(adults) };
                if (ChildrenSaid().Match(text) is { Success: true } children)
                    said = said with { Children = Whole(children) };
                if (AgesSaid().Match(text) is { Success: true } ages)
                    said = said with { Ages = [.. Digits().Matches(ages.Value).Select(match => int.Parse(match.Value, CultureInfo.InvariantCulture))] };
                if (ChannelSaid().Match(text) is { Success: true } channel)
                    said = said with { Channel = channel.Value.ToLowerInvariant() switch { "airbnb" => "airbnb", "booking.com" => "bookingCom", _ => "direct" } };
                if (Accepts().IsMatch(text))
                    said = said with { Accepted = true };
                if (TotalSaid().Match(text) is { Success: true } agreed)
                    said = said with { Agreed = decimal.Parse(agreed.Groups[1].Value, CultureInfo.InvariantCulture) };
                if (NameSaid().Match(text) is { Success: true } name)
                    said = said with { Name = name.Groups[1].Value.Trim() };
                if (text.Contains("[email]", StringComparison.Ordinal))
                    said = said with { HasEmail = true };
            }

            return said;
        }

        private static int Whole(Match match) => int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
    }

    [GeneratedRegex(@"\d{2}/\d{2}/\d{4}")]
    private static partial Regex Date();

    [GeneratedRegex(@"dal (\d{2}/\d{2}/\d{4}) al (\d{2}/\d{2}/\d{4})")]
    private static partial Regex Between();

    [GeneratedRegex(@"[Aa]rriva(?:no)? il (\d{2}/\d{2}/\d{4})")]
    private static partial Regex Arrives();

    [GeneratedRegex(@"[Pp]art(?:e|ono) il (\d{2}/\d{2}/\d{4})")]
    private static partial Regex Leaves();

    [GeneratedRegex(@"(\d+) nott")]
    private static partial Regex NightsSaid();

    [GeneratedRegex(@"(\d+) adult")]
    private static partial Regex AdultsSaid();

    [GeneratedRegex(@"(\d+) bambin")]
    private static partial Regex ChildrenSaid();

    [GeneratedRegex(@"(?:\d+(?:, | e )?)+ ann")]
    private static partial Regex AgesSaid();

    [GeneratedRegex(@"\d+")]
    private static partial Regex Digits();

    [GeneratedRegex(@"diretta|per telefono|Airbnb|Booking\.com", RegexOptions.IgnoreCase)]
    private static partial Regex ChannelSaid();

    [GeneratedRegex(@"va bene", RegexOptions.IgnoreCase)]
    private static partial Regex Accepts();

    [GeneratedRegex(@"(\d+(?:\.\d+)?) euro")]
    private static partial Regex TotalSaid();

    [GeneratedRegex(@"(?:a nome di|[Ss]i chiama) (\[[^\]]+\]|[^.,\d]+)")]
    private static partial Regex NameSaid();
}

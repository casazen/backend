using System.Collections.Frozen;
using System.Globalization;
using Casazen.Core.Search;

namespace Casazen.Infrastructure.Agents.Services.Builder;

/// <summary>The words an answer to a question about one value is made of, in the languages of the app and folded: with no accents and no capitals.</summary>
internal static class BuilderAnswerWords
{
    /// <summary>They change nothing of what an answer says. «Circa», «forse», «almeno», «alle» and «non» do, and are not here.</summary>
    public static readonly FrozenSet<string> Fillers = Set(
        """
        il lo la i gli le l un uno una dell del della dei delle di d da dal dalla dai a ad al alla ai in nel nella nell su per con e ed o ecco allora ciao grazie prego favore piacere
        sono siamo sara saranno si tratta tutto tutti solo mi ci ho ha hanno abbiamo viene vengono direi
        the an of on to from for and is are it its they he she we there will be s just only please thanks thank you hi hello
        prenotazione ospite ospita guest guests stay stays staying resta restano rimane rimangono sta stanno casa
        """);

    public static readonly FrozenSet<string> Agrees = Set("si yes yep ok okay va vanno bene certo giusto esatto perfetto corretto confermo accordo cosi right correct fine sure perfect good confirm that");

    public static readonly FrozenSet<string> None = Set("no nope nessun nessuno nessuna senza none without");

    public static readonly FrozenSet<string> Adults = Set("adulti adulto adulta adults adult grandi");

    public static readonly FrozenSet<string> Children = Set("bambini bambino bambina bambine bimbi bimbo bimba bimbe figli figlio figlia children child kids kid");

    public static readonly FrozenSet<string> People = Set("persone persona people person ospiti ospite guests guest");

    public static readonly FrozenSet<string> Couples = Set("coppia couple");

    public static readonly FrozenSet<string> Years = Set("anni anno years year old aged age eta");

    public static readonly FrozenSet<string> Nights = Set("notte notti night nights");

    public static readonly FrozenSet<string> Weeks = Set("settimana settimane week weeks");

    public static readonly FrozenSet<string> Articles = Set("un uno una one a an");

    public static readonly FrozenSet<string> AroundADay = Set("giorno arriva arrivano arrivo arrivera parte partono partenza riparte ripartono fino check in out checkin checkout day arrive arrives arriving arrival leave leaves leaving departure until till dal al");

    public static readonly FrozenSet<string> OfAPrice = Set("prezzo totale price total costa costano paga pagano pays pay concordato concordati deciso agreed accordo accordati facciamo metti fai");

    public static readonly FrozenSet<string> OfTheOffer = Set("prezzo totale importo cifra calcolato calcolata proposto proposta quello questo price total amount calculated proposed one");

    public static readonly FrozenSet<string> OfAContact = Set("email mail posta indirizzo address telefono tel cell cellulare numero phone number mobile sua suo his her their questa questo this");

    public static readonly FrozenDictionary<string, string> Currencies = new[] { ("EUR", "eur euro euros"), ("CHF", "chf franchi francs fr"), ("USD", "usd dollari dollars"), ("GBP", "gbp sterline pounds") }
        .SelectMany(currency => currency.Item2.Split(' ').Select(word => (word, currency.Item1)))
        .ToFrozenDictionary(pair => pair.word, pair => pair.Item2, StringComparer.Ordinal);

    /// <summary>What nobody is called: with one of these two words are a sentence.</summary>
    public static readonly FrozenSet<string> NotNames = Set(
        """
        non no si ok va bene certo forse boh mah so sai sa sapere ancora adesso ora subito dopo prima poi domani oggi ieri aspetta aspettiamo attendi un attimo momento lascia lasciamo perdere stare
        annulla annullare cancella cancellare elimina ferma fermati stop basta anzi invece ma pero cambia cambiamo cambiare altro altra altri altre stesso stessa casa case prenotazione prenotazioni
        ospite ospiti cliente clienti persona persone nome cognome email mail telefono numero data date giorno notti notte prezzo euro quello quella questo questa loro suo sua che chi come dove quando
        perche cosa quanto quale devo devi deve vuole vorrei voglio puoi posso chiedi chiedere chiedo scrivi scrivo manda metti usa fai fare faccio dimmi mi ti ci lui lei noi voi ho hai ha hanno
        e o con per il gli nel nella sono sei siamo tutto tutti niente nulla nessuno mattina sera pomeriggio
        not don know yet wait later cancel delete never mind change instead other another same house home booking bookings guest guests customer client name surname last first phone number date day night nights
        price that this who what where when why how i we you they he she it is are am was have has had want need should can could ask tell send put use make do the and or with for from to of tomorrow today
        yesterday none nobody nothing everything please thanks thank sorry hello yes sure actually
        """);

    private static readonly FrozenDictionary<string, int> Numbers = new[]
        {
            "zero", "uno un una one", "due two", "tre three", "quattro four", "cinque five", "sei six", "sette seven", "otto eight", "nove nine", "dieci ten", "undici eleven", "dodici twelve",
            "tredici thirteen", "quattordici fourteen", "quindici fifteen", "sedici sixteen", "diciassette seventeen", "diciotto eighteen", "diciannove nineteen", "venti twenty",
        }
        .SelectMany((words, number) => words.Split(' ').Select(word => (word, number)))
        .ToFrozenDictionary(pair => pair.word, pair => pair.number, StringComparer.Ordinal);

    public static IReadOnlyList<string> Of(string text) => SearchText.Fold(text).Split(' ', StringSplitOptions.RemoveEmptyEntries);

    public static IReadOnlyList<string> Without(IReadOnlyList<string> words, params ReadOnlySpan<FrozenSet<string>> sets)
    {
        var left = new List<string>(words);
        foreach (var set in sets)
            left.RemoveAll(set.Contains);
        return left;
    }

    public static int? NumberOf(string word) =>
        int.TryParse(word, NumberStyles.None, CultureInfo.InvariantCulture, out var digits) ? digits : Numbers.TryGetValue(word, out var number) ? number : null;

    private static FrozenSet<string> Set(string words) => words.Split([' ', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries).ToFrozenSet(StringComparer.Ordinal);
}

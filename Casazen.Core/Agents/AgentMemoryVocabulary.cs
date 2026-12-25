using Casazen.Core.Search;

namespace Casazen.Core.Agents;

/// <summary>The closed list of the topics a memory can be about, with the Italian and English words that say them.</summary>
public static class AgentMemoryVocabulary
{
    public const string CheckIn = "checkin";
    public const string CheckOut = "checkout";
    public const string Cleaning = "cleaning";
    public const string Linen = "linen";
    public const string Laundry = "laundry";
    public const string Keys = "keys";
    public const string Parking = "parking";
    public const string Wifi = "wifi";
    public const string Price = "price";
    public const string Discount = "discount";
    public const string MinimumStay = "minstay";
    public const string Deposit = "deposit";
    public const string Work = "work";
    public const string Contact = "contact";
    public const string Message = "message";
    public const string Supplier = "supplier";

    // Longer phrases first: «self check in» has to win over «check in».
    private static readonly (string Phrase, string Word)[] Phrases =
    [
        ("self check in", "selfcheckin"), ("early check in", "earlycheckin"), ("late check out", "latecheckout"), ("self checkin", "selfcheckin"), ("early checkin", "earlycheckin"),
        ("late checkout", "latecheckout"), ("check in", CheckIn), ("check out", CheckOut), ("wi fi", Wifi), ("soggiorno minimo", MinimumStay), ("minimo soggiorno", MinimumStay),
        ("notti minime", MinimumStay), ("minimo notti", MinimumStay), ("minimum stay", MinimumStay), ("minimum nights", MinimumStay), ("aria condizionata", "airconditioning"),
        ("air conditioning", "airconditioning"), ("posto auto", Parking), ("fine settimana", "weekend"), ("day off", "dayoff"), ("prima colazione", "breakfast"),
        // «prima dell'arrivo» says when, «contatta prima Marco» says who: only the second one is a choice.
        ("prima di", ""), ("prima del", ""), ("prima dell", ""), ("prima dello", ""), ("prima della", ""), ("prima delle", ""), ("prima dei", ""), ("prima degli", ""),
    ];

    private static readonly Dictionary<string, string> Topics = Build(
        (CheckIn, "checkin arrivo arrivi arrival arrivals arriva arrivano arrive arrives"),
        (CheckOut, "checkout partenza partenze uscita uscire esce escono departure departures leave leaves"),
        ("selfcheckin", "selfcheckin cassetta keybox lockbox"),
        (Cleaning, "pulizia pulizie pulire pulisce puliscono pulita cleaning cleanings clean cleans cleaner"),
        (Linen, "biancheria lenzuola lenzuolo asciugamani asciugamano linen linens sheets towels"),
        (Laundry, "lavanderia laundry"),
        (Keys, "chiave chiavi key keys"),
        (Parking, "parcheggio parcheggiare garage parking park"),
        (Wifi, "wifi internet"),
        (Price, "prezzo prezzi tariffa tariffe costo costa price prices rate rates cost costs"),
        (Discount, "sconto sconti scontare discount discounts"),
        (MinimumStay, "minstay"),
        (Deposit, "cauzione deposito deposit"),
        (Work, "lavora lavorano lavorare lavoro disponibile disponibili disponibilita work works working available dayoff riposa riposo"),
        (Contact, "contatta contattare contattate chiama chiamare chiamate assegna assegnare scegli scegliere manda affida contact call assign choose pick"),
        (Message, "messaggio messaggi scrivi scrivere scrive risposta rispondi rispondere message messages write reply answer"),
        (Supplier, "fornitore fornitori supplier suppliers"),
        ("pets", "animale animali cane cani gatto gatti pet pets dog dogs cat cats"),
        ("smoking", "fumo fumare fumatori smoke smoking"),
        ("earlycheckin", "earlycheckin"),
        ("latecheckout", "latecheckout"),
        ("directions", "indicazioni istruzioni directions instructions"),
        ("luggage", "bagaglio bagagli valigie luggage suitcases"),
        ("transfer", "transfer navetta shuttle taxi"),
        ("crib", "culla culle lettino crib cot"),
        ("beds", "letto letti matrimoniale singoli bed beds"),
        ("breakfast", "colazione colazioni breakfast"),
        ("invoice", "fattura fatture fatturare invoice invoices"),
        ("receipt", "ricevuta ricevute receipt receipts"),
        ("review", "recensione recensioni review reviews"),
        ("maintenance", "manutenzione riparazione riparare guasto maintenance repair repairs"),
        ("heating", "riscaldamento termosifoni caldaia heating boiler"),
        ("airconditioning", "airconditioning climatizzatore condizionatore"),
        ("pool", "piscina pool"),
        ("garbage", "spazzatura rifiuti immondizia garbage trash rubbish"),
        ("noise", "rumore rumori silenzio noise quiet"),
        ("tone", "lei tu tono formale informale tone formal informal"),
        ("late", "tardi tardo tardivo tardiva notte late night"),
        ("early", "presto anticipo anticipato anticipata early"),
        ("guests", "ospite ospiti guest guests cliente clienti"),
        ("owner", "proprietario proprietaria proprietari owner owners"),
        ("mon", "lunedi monday mondays"),
        ("tue", "martedi tuesday tuesdays"),
        ("wed", "mercoledi wednesday wednesdays"),
        ("thu", "giovedi thursday thursdays"),
        ("fri", "venerdi friday fridays"),
        ("sat", "sabato sabati saturday saturdays"),
        ("sun", "domenica domeniche sunday sundays"),
        ("weekend", "weekend weekends"));

    private static readonly Dictionary<string, string> Markers = Build(
        (AgentMemoryKey.No, "non no mai nessun nessuno nessuna senza not never none without don doesn dont doesnt cannot vietato vietati vietata forbidden"),
        (AgentMemoryKey.First, "prima primo first"),
        (AgentMemoryKey.Only, "solo soltanto solamente only just"),
        (AgentMemoryKey.Always, "sempre always"));

    private static readonly HashSet<string> Fillers = Words(
        "a ad al allo alla ai agli alle da dal dallo dalla dai dagli dalle di del dello della dei degli delle in nel nello nella nei negli nelle su sul sullo sulla sui sugli sulle con col per "
        + "tra fra il lo la i gli le un uno una e ed o od ma se che chi cui ci si ne mi ti vi e sono essere ha hanno avere va vanno fare fa fai deve devono devi vuole vogliono quando quanto "
        + "come piu ogni tutti tutte tutto anche questo questa questi queste quello quella quelli quelle suo sua suoi sue loro casa case appartamento appartamenti ora ore giorno giorni bisogna "
        + "the an and or of to for with at by from on is are be been has have do does did must should will would when where who which that this these those it its their his her our your my all every "
        + "each any as if than then so also house houses home homes apartment apartments hour hours day days need needs").ToHashSet(StringComparer.Ordinal);

    public static IReadOnlyList<string> Words(string? text)
    {
        var folded = $" {SearchText.Fold(text)} ";
        foreach (var (phrase, word) in Phrases)
            folded = folded.Replace($" {phrase} ", $" {word} ", StringComparison.Ordinal);
        return folded.Split(' ', StringSplitOptions.RemoveEmptyEntries);
    }

    public static string? TopicOf(string word) => Topics.GetValueOrDefault(word);

    public static string? MarkerOf(string word) => Markers.GetValueOrDefault(word);

    public static bool IsFiller(string word) => word is { Length: < 2 } || Fillers.Contains(word);

    /// <summary>The topics a text speaks of, to look for the memories about them.</summary>
    public static IReadOnlyList<string> TopicsOf(string? text) =>
        [.. Words(text).Select(TopicOf).OfType<string>().Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];

    /// <summary>«ospite» and «ospiti» are the same word: in both languages the end changes more than the rest.</summary>
    public static string Stem(string word) => word.Length switch
    {
        > 4 when word[^1] is 'a' or 'e' or 'i' or 'o' or 's' => word[..^1],
        _ => word,
    };

    public static string DayTopic(DayOfWeek day) => day switch
    {
        DayOfWeek.Monday => "mon",
        DayOfWeek.Tuesday => "tue",
        DayOfWeek.Wednesday => "wed",
        DayOfWeek.Thursday => "thu",
        DayOfWeek.Friday => "fri",
        DayOfWeek.Saturday => "sat",
        _ => "sun",
    };

    private static Dictionary<string, string> Build(params (string Topic, string Words)[] entries) => entries
        .SelectMany(entry => entry.Words.Split(' ').Select(word => (word, entry.Topic)))
        .ToDictionary(pair => pair.word, pair => pair.Topic, StringComparer.Ordinal);
}

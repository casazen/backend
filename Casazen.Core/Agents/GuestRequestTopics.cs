using Casazen.Core.Search;

namespace Casazen.Core.Agents;

/// <summary>
/// What a guest asks, read from a message with a closed list of words in the languages of the check-in. Only the topic leaves this class: the text is never kept, and no AI reads it.
/// </summary>
public static class GuestRequestTopics
{
    public const string SelfCheckIn = "selfcheckin";
    public const string EarlyCheckIn = "earlycheckin";
    public const string LateCheckOut = "latecheckout";
    public const string Parking = AgentMemoryVocabulary.Parking;
    public const string Wifi = AgentMemoryVocabulary.Wifi;
    public const string Directions = "directions";
    public const string Luggage = "luggage";
    public const string Crib = "crib";
    public const string Pets = "pets";
    public const string Invoice = "invoice";
    public const string Breakfast = "breakfast";
    public const string Transfer = "transfer";
    public const string AirConditioning = "airconditioning";

    // The start of a word is enough («parchegg» finds «parcheggio» and «parcheggiare»); a phrase has to be there as it is.
    private static readonly (string Topic, string[] Signs)[] Signs =
    [
        (SelfCheckIn, ["self check in", "self checkin", "selfcheckin", "cassetta di sicurezza per le chiavi", "cassetta delle chiavi", "cassetta portachiavi", "keybox", "key box", "lockbox", "lock box",
            "entrare da soli", "entrare in autonomia", "ingresso autonomo", "check in autonomo", "check in on our own", "schlusselbox", "schluesselbox", "boite a cles", "caja de llaves", "arrivee autonome"]),
        (EarlyCheckIn, ["early check in", "early checkin", "check in anticipato", "anticipare il check in", "anticipare l arrivo", "arrivare prima", "entrare prima", "check in earlier", "arrive earlier",
            "fruher einchecken", "frueher einchecken", "arriver plus tot", "llegar antes", "entrada anticipada"]),
        (LateCheckOut, ["late check out", "late checkout", "posticipare il check out", "check out posticipato", "uscire piu tardi", "lasciare piu tardi", "lasciare la casa piu tardi", "check out later",
            "leave later", "spater auschecken", "spaeter auschecken", "partir plus tard", "salir mas tarde", "salida tardia"]),
        (Parking, ["parchegg", "parking", "park the car", "posto auto", "garage", "parkplatz", "parken", "aparcamiento", "stationnement", "se garer"]),
        (Wifi, ["wifi", "wi fi", "wlan", "password di internet", "internet password"]),
        (Directions, ["indicazioni", "come si arriva", "come arriviamo", "come arrivare", "come raggiung", "directions", "how do we get", "how to get", "how do i get", "wegbeschreibung", "wie kommen wir",
            "itineraire", "comment arriver", "como llegar", "como llegamos"]),
        (Luggage, ["bagagl", "valigi", "luggage", "suitcase", "gepack", "gepaeck", "koffer", "valise", "equipaje", "maleta"]),
        (Crib, ["culla", "lettino", "seggiolone", "crib", "baby bed", "cot", "high chair", "highchair", "babybett", "kinderbett", "hochstuhl", "lit bebe", "chaise haute", "cuna", "trona"]),
        (Pets, ["animali", "cane", "cagnolin", "cagnetta", "gatto", "dog", "dogs", "pet", "pets", "hund", "haustier", "chien", "animaux", "perro", "mascota"]),
        (Invoice, ["fattura", "fatturazione", "invoice", "rechnung", "facture", "factura"]),
        (Breakfast, ["colazione", "breakfast", "fruhstuck", "fruehstueck", "petit dejeuner", "desayuno"]),
        (Transfer, ["transfer", "navetta", "shuttle", "taxi", "aeroport", "airport", "flughafen", "aeropuerto"]),
        (AirConditioning, ["aria condizionata", "condizionator", "climatizzat", "air conditioning", "air con", "klimaanlage", "climatisation", "aire acondicionado"]),
    ];

    // Words so short that their start would find something else: «cot» is not «cotone», «cane» is not «canestro».
    private static readonly HashSet<string> Whole = new(["cane", "gatto", "dog", "dogs", "pet", "pets", "cot", "crib", "hund", "cuna", "trona", "culla", "perro", "chien", "taxi", "wlan", "parken"], StringComparer.Ordinal);

    public static IReadOnlyList<string> All { get; } = [.. Signs.Select(sign => sign.Topic)];

    public static IReadOnlySet<string> Of(string? text)
    {
        var folded = $" {SearchText.Fold(text)} ";
        return Signs
            .Where(entry => entry.Signs.Any(sign => folded.Contains(sign.Contains(' ', StringComparison.Ordinal) || Whole.Contains(sign) ? $" {sign} " : $" {sign}", StringComparison.Ordinal)))
            .Select(entry => entry.Topic)
            .ToHashSet(StringComparer.Ordinal);
    }
}

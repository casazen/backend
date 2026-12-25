using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Entities;
using Casazen.Core.Enums;
using Casazen.Core.GuestPortal;

namespace Casazen.Tests.Integration.Agents.Stays;

internal sealed record GuideCase(string Name)
{
    public ProviderFault Fault { get; init; }

    /// <summary>Whether a person added a sentence to the flow, so that the AI decides instead of the rules. Unset, the case ends the same way with both.</summary>
    public bool? InOwnWords { get; init; }

    public Action<Property>? House { get; init; }

    public GuestHouseGuide? Before { get; init; }

    /// <summary>What the person answers for a section. A section that is not here keeps its usual answer; <c>null</c> leaves the question open.</summary>
    public IReadOnlyDictionary<string, PersonReply?> Replies { get; init; } = new Dictionary<string, PersonReply?>();

    /// <summary>The sections the person is asked about, in order.</summary>
    public IReadOnlyList<string> Asked { get; init; } = GuideCases.Unknown;

    /// <summary>The sections that end up different from the usual answers; <c>null</c> for one that stays empty.</summary>
    public IReadOnlyDictionary<string, string?> Written { get; init; } = new Dictionary<string, string?>();

    public AgentRunStatus End { get; init; } = AgentRunStatus.Done;

    public string? EndCode { get; init; }

    public IReadOnlyList<string> Secrets { get; init; } = [];

    public override string ToString() => Name;
}

internal static class GuideCases
{
    /// <summary>What CasaZen cannot know by itself of the house of the cases.</summary>
    public static IReadOnlyList<string> Unknown { get; } = ["arrival", "parking", "house", "departure", "localTips"];

    /// <summary>The guide when the person answers everything: their words, and the hours CasaZen already knew.</summary>
    public static IReadOnlyDictionary<string, string> Usual { get; } = new Dictionary<string, string>
    {
        ["arrival"] = "Dalla stazione prendete il viale a destra, siamo al terzo piano",
        ["checkInHours"] = "Gli ospiti entrano dalle 15:00.",
        ["parking"] = "Il parcheggio è nel cortile ed è gratuito",
        ["house"] = "L’acqua calda arriva dopo 2 minuti",
        ["departure"] = "Chiudete le finestre e portate via i rifiuti",
        ["checkOutHours"] = "Gli ospiti escono entro le 10:00.",
        ["localTips"] = "Il forno in piazza apre alle 7",
    };

    private static readonly string[] FromParking = ["parking", "house", "departure", "checkOutHours", "localTips"];

    public static IReadOnlyList<GuideCase> All { get; } =
    [
        new("tutto a domande"),
        new("il parcheggio CasaZen lo sa già")
        {
            House = house => house.Amenities = [PropertyAmenity.FreeParking],
            Asked = ["arrival", "house", "departure", "localTips"],
            Written = new Dictionary<string, string?> { ["parking"] = "C’è un parcheggio gratuito." },
        },
        new("due risposte sono «non lo so»")
        {
            Replies = new Dictionary<string, PersonReply?> { ["parking"] = PersonReply.Says("Non lo so."), ["localTips"] = PersonReply.Says("Salta questa.") },
            Written = Empty("parking", "localTips"),
        },
        new("la persona dice basta")
        {
            Replies = new Dictionary<string, PersonReply?> { ["parking"] = PersonReply.Says("Basta così, grazie.") },
            Asked = ["arrival", "parking"],
            Written = Empty(FromParking),
        },
        new("nella risposta c’è il codice del cancello")
        {
            Replies = new Dictionary<string, PersonReply?> { ["parking"] = PersonReply.Says("Nel cortile. Il codice del cancello è 4589.") },
            Written = new Dictionary<string, string?> { ["parking"] = "Nel cortile" },
            Secrets = ["4589"],
        },
        new("due parti sono già scritte")
        {
            Before = new GuestHouseGuide { Arrival = "Suonate al citofono blu.", LocalTips = "La trattoria all’angolo." },
            Asked = ["parking", "house", "departure"],
            Written = new Dictionary<string, string?> { ["arrival"] = "Suonate al citofono blu.", ["localTips"] = "La trattoria all’angolo." },
        },
        new("è già tutta scritta")
        {
            Before = new GuestHouseGuide { Arrival = "a", CheckInHours = "b", Parking = "c", House = "d", Departure = "e", CheckOutHours = "f", LocalTips = "g" },
            Asked = [],
            Written = new Dictionary<string, string?>
            {
                ["arrival"] = "a", ["checkInHours"] = "b", ["parking"] = "c", ["house"] = "d", ["departure"] = "e", ["checkOutHours"] = "f", ["localTips"] = "g",
            },
        },
        new("inventa una distanza") { Fault = ProviderFault.Invents, InOwnWords = true, Asked = ["arrival", "house", "departure", "localTips"], Written = Empty("parking") },
        new("inventa un codice") { Fault = ProviderFault.InsistsOnInventing, InOwnWords = true, Asked = ["arrival", "house", "departure", "localTips"], Written = Empty("parking") },
        new("la persona smette di rispondere")
        {
            Replies = new Dictionary<string, PersonReply?> { ["parking"] = null },
            Asked = ["arrival", "parking"],
            Written = Empty(FromParking),
            End = AgentRunStatus.HandedOver,
            EndCode = AgentReasons.ConfirmExpired,
        },
        new("la persona continua da sola")
        {
            Replies = new Dictionary<string, PersonReply?> { ["parking"] = PersonReply.No },
            Asked = ["arrival", "parking"],
            Written = Empty(FromParking),
            End = AgentRunStatus.HandedOver,
            EndCode = AgentReasons.TakenOver,
        },
        new("il fornitore sbaglia una volta") { Fault = ProviderFault.FailsOnce },
        new("argomenti sbagliati una volta") { Fault = ProviderFault.WritesBadArgumentsOnce },
        new("dice di avere finito senza chiedere nulla") { Fault = ProviderFault.SaysDoneTooSoon, InOwnWords = true },
        new("il fornitore non risponde")
        {
            Fault = ProviderFault.NeverAnswers,
            InOwnWords = true,
            Asked = [],
            Written = Empty([.. Usual.Keys]),
            End = AgentRunStatus.HandedOver,
            EndCode = AgentReasons.AiUnavailable,
        },
        new("il fornitore non risponde quando serve scrivere")
        {
            Fault = ProviderFault.NeverAnswers,
            InOwnWords = false,
            Asked = ["arrival"],
            Written = Empty([.. Usual.Keys]),
            End = AgentRunStatus.HandedOver,
            EndCode = AgentReasons.AiUnavailable,
        },
        new("la persona non sa niente e l’AI non serve")
        {
            Fault = ProviderFault.NeverAnswers,
            InOwnWords = false,
            Replies = Unknown.ToDictionary(section => section, _ => (PersonReply?)PersonReply.Says("Non lo so.")),
            Written = Empty([.. Unknown]),
        },
    ];

    private static Dictionary<string, string?> Empty(params string[] sections) => sections.ToDictionary(section => section, _ => (string?)null);
}

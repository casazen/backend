using Casazen.Core.Entities.Enums;

namespace Casazen.Core.Agents;

public static class OperatorActionCodes
{
    public const string MessageSend = "message.send";
    public const string CleaningRequest = "cleaning.request";
    public const string ServiceRequest = "service.request";
    public const string SupplierChoose = "supplier.choose";
    public const string SupplierRemind = "supplier.remind";
    public const string PriceChange = "price.change";
    public const string CalendarBlock = "calendar.block";
    public const string ReceiptUpload = "receipt.upload";
    public const string ListExport = "list.export";
    public const string DraftApprove = "draft.approve";
}

/// <param name="ToolAreas">The areas of the tools (<c>area.action</c>) that do the same work: a flow with a write tool of these areas already covers the action.</param>
/// <param name="RoutineActions">The actions of the routines that do the same work.</param>
/// <param name="MinutesSaved">How long it takes by hand, to put first what saves more time.</param>
public sealed record OperatorActionKind(string Code, IReadOnlyList<string> ToolAreas, IReadOnlyList<RoutineActionType> RoutineActions, int MinutesSaved);

/// <summary>The only actions of the operators that are written down. Anything else a person does in CasaZen leaves no trace here.</summary>
public static class OperatorActionCatalog
{
    private static readonly OperatorActionKind[] Kinds =
    [
        new(OperatorActionCodes.MessageSend, ["message", "messages", "guest", "guests"], [RoutineActionType.MessageToGuest, RoutineActionType.RequestReview, RoutineActionType.SendAccessCode], 4),
        new(OperatorActionCodes.CleaningRequest, ["cleaning", "supplier", "suppliers"], [RoutineActionType.CreateCleaningRequest], 6),
        new(OperatorActionCodes.ServiceRequest, ["supplier", "suppliers", "service"], [], 6),
        new(OperatorActionCodes.SupplierChoose, ["supplier", "suppliers", "cleaning"], [], 3),
        new(OperatorActionCodes.SupplierRemind, ["supplier", "suppliers", "cleaning"], [], 3),
        new(OperatorActionCodes.PriceChange, ["price", "prices", "pricing"], [], 5),
        new(OperatorActionCodes.CalendarBlock, ["calendar"], [], 3),
        new(OperatorActionCodes.ReceiptUpload, ["compliance", "receipt", "receipts", "portal"], [], 8),
        new(OperatorActionCodes.ListExport, ["export", "exports", "report", "reports"], [], 5),
        new(OperatorActionCodes.DraftApprove, ["message", "messages", "review", "reviews"], [], 2),
    ];

    private static readonly Dictionary<string, OperatorActionKind> ByCode = Kinds.ToDictionary(kind => kind.Code, StringComparer.Ordinal);

    public static IReadOnlyList<OperatorActionKind> All => Kinds;

    public static OperatorActionKind? Find(string code) => ByCode.GetValueOrDefault(code);

    public static bool DoesTheSame(this OperatorActionKind kind, string tool)
    {
        ArgumentNullException.ThrowIfNull(kind);
        ArgumentNullException.ThrowIfNull(tool);
        var dot = tool.IndexOf('.', StringComparison.Ordinal);
        return dot > 0 && kind.ToolAreas.Contains(tool[..dot], StringComparer.Ordinal);
    }
}

public static class OperatorActionConditions
{
    public const string LateArrival = "guest.arrival.after21";
    public const string DayPrefix = "day.";
    public const string CategoryPrefix = "category.";
    public const string ReasonPrefix = "reason.";
    public const string ProofPrefix = "proof.";
    public const string ListPrefix = "list.";
    public const string ItemPrefix = "item.";
    public const string SituationPrefix = "situation.";
    public const string WeekendNights = "nights.weekend";
    public const string WeekNights = "nights.week";

    // What the person decided, kept apart from the situation: a habit is the same choice in the same situation.
    public const string ChoicePrefix = "choice.";
    public const string ChoiceTemplate = "choice.template.";
    public const string ChoiceByHand = "choice.byHand";
    public const string ChoiceSupplier = "choice.supplier.";
    public const string ChoiceUp = "choice.up";
    public const string ChoiceDown = "choice.down";
    public const string ChoiceAsWritten = "choice.asWritten";
    public const string ChoiceEdited = "choice.edited";

    private const char Separator = ' ';

    public static string? Join(IEnumerable<string?> codes)
    {
        ArgumentNullException.ThrowIfNull(codes);
        var kept = codes.OfType<string>().Where(IsCode).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        while (kept.Count > 0 && kept.Sum(code => code.Length + 1) > Entities.OperatorAction.ConditionsMaxLength)
            kept.RemoveAt(kept.Count - 1);
        return kept.Count == 0 ? null : string.Join(Separator, kept);
    }

    public static (IReadOnlyList<string> Situation, string? Choice) Split(string? conditions)
    {
        var codes = (conditions ?? string.Empty).Split(Separator, StringSplitOptions.RemoveEmptyEntries);
        return ([.. codes.Where(code => !code.StartsWith(ChoicePrefix, StringComparison.Ordinal))], codes.FirstOrDefault(code => code.StartsWith(ChoicePrefix, StringComparison.Ordinal)));
    }

    public static IReadOnlyList<string> WithoutDay(IEnumerable<string> situation) => [.. situation.Where(code => !code.StartsWith(DayPrefix, StringComparison.Ordinal))];

    public static string DayOf(DayOfWeek day) => DayPrefix + AgentMemoryVocabulary.DayTopic(day);

    // Codes and identifiers only: a text that got here by mistake has spaces or accents, and is dropped.
    private static bool IsCode(string code) => code.Length is > 0 and <= 80 && code.All(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '-' or '_');
}

/// <summary>When an action happens with respect to the stay it is about: what makes «il giorno prima dell'arrivo» the same moment for different guests.</summary>
public static class OperatorActionMoments
{
    public const string Stay = "stay";

    private const string Arrival = "arrival";
    private const string Departure = "departure";
    private const int NearDays = 3;
    private const int WeekDays = 7;

    public static string OfStay(DateOnly today, DateOnly arrival, DateOnly departure)
    {
        if (today <= arrival)
            return Before(Arrival, arrival.DayNumber - today.DayNumber);
        if (today < departure)
            return Stay;

        var after = today.DayNumber - departure.DayNumber;
        return after switch
        {
            0 => "departure-0d",
            <= NearDays => $"departure+{after}d",
            <= WeekDays => "departure+week",
            _ => "departure+later",
        };
    }

    public static string OfNight(DateOnly today, DateOnly night) => Before("night", Math.Max(0, night.DayNumber - today.DayNumber));

    private static string Before(string anchor, int days) => days switch
    {
        <= NearDays => $"{anchor}-{days}d",
        <= WeekDays => $"{anchor}-week",
        _ => $"{anchor}-early",
    };
}

using Casazen.Core.Entities.Enums;

namespace Casazen.Core.Demo;

public static partial class DemoShowcaseCatalog
{
    public static IReadOnlyList<DemoRoutineInstructionTemplate> RoutineInstructionExamples { get; } =
    [
        new("Per i soggiorni di almeno 7 notti scrivi all’ospite dopo 3 giorni", RoutineEventType.AfterCheckin, 3, RoutineActionType.MessageToGuest, 7, null, Scenario.DashboardTodayCards),
        new("Avvisa il team quando arriva una prenotazione per 6 o più ospiti", RoutineEventType.BookingConfirmed, null, RoutineActionType.NotifyTeam, null, 6, Scenario.DashboardTodayCards),
        new("Il giorno dopo la partenza chiedi una recensione", RoutineEventType.AfterCheckout, 1, RoutineActionType.RequestReview, null, null, Scenario.DashboardTodayCards),
    ];
}

public sealed record DemoRoutineInstructionTemplate(
    string Text, RoutineEventType Event, int? Days, RoutineActionType Action, int? MinNights, int? MinGuests, string Scenario);

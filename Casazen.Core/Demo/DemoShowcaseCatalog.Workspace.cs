using Casazen.Core.Bookings.Enums;
using Casazen.Core.CheckIn.Services;

namespace Casazen.Core.Demo;

public static partial class DemoShowcaseCatalog
{
    public static IReadOnlyList<DemoPropertyGroupTemplate> PropertyGroupExamples { get; } =
    [
        new("Lago TEST", "#1A7F5A", 0, Scenario.PlannerCompactGroups),
        new("Città TEST", "#2F5DA8", 1, Scenario.PlannerCompactGroups),
    ];

    public static IReadOnlyList<DemoPlannerIdentityTemplate> PlannerIdentityExamples { get; } =
    [
        new("villa-lago", "VLG", "Villa Lago", "Lago TEST", Scenario.PlannerCompactGroups),
        new("appartamento-brera", "BRE", "Brera", "Città TEST", Scenario.PlannerCompactGroups),
        new("bilocale-navigli", "NAV", "Navigli", "Città TEST", Scenario.PlannerCompactGroups),
    ];

    public static IReadOnlyList<DemoBookingNoteTemplate> BookingNoteExamples { get; } =
    [
        new("villa-lago", "arrivo", BookingNoteAudience.Staff, "Ospite abituale: preparare la culla (TEST)", Scenario.BookingWorkspaceNotes),
        new("villa-lago", "arrivo", BookingNoteAudience.Owner, "Soggiorno confermato con tariffa non rimborsabile (TEST)", Scenario.BookingWorkspaceNotes),
        new("villa-lago", "arrivo", BookingNoteAudience.Cleaning, "Lasciare tre set di asciugamani (TEST)", Scenario.BookingWorkspaceNotes),
    ];

    public static IReadOnlyList<DemoPaymentLinkTemplate> PaymentLinkExamples { get; } =
    [
        new("villa-lago", "arrivo", 50m, "Acconto pulizie extra TEST", Scenario.BookingWorkspaceNotes),
    ];

    public static DemoStayJourneyTemplate StayJourneySettingsExample { get; } =
        new(48, ["cleaning"], Scenario.StayJourneyBlocked);

    public static IReadOnlyList<DemoStayJourneyBookingTemplate> StayJourneyBookingExamples { get; } =
    [
        new("villa-lago", "arrivo", "identity", Scenario.StayJourneyBlocked),
    ];

    public static IReadOnlyList<DemoStayTaskTemplate> StayTaskExamples { get; } =
    [
        new("villa-lago", "arrivo", "identity", Scenario.StayTasksPanel),
        new("villa-lago", "arrivo", "extraRequest", Scenario.StayTasksPanel),
        new("villa-lago", "arrivo", "payment", Scenario.StayTasksPanel),
    ];

    public static IReadOnlyList<DemoCheckinQueueTemplate> CheckinQueueExamples { get; } =
    [
        new("villa-lago", "arrivo", CheckinQueueFilter.ToVerify, CheckinCaseKind.Verification, CheckinCaseReasons.FaceMatchBelowThreshold,
            CheckinQueueEvents.IdentityToVerify, Scenario.CheckinQueueCases),
    ];

    public static IReadOnlyList<DemoOwnerBookingNetTemplate> OwnerBookingNetExamples { get; } =
    [
        new("villa-lago", "arrivo", "TEST Proprietario Lago", 100m, 1050m, -186m, -172.80m, -60m, Scenario.OwnerBookingNet),
    ];
}

public sealed record DemoBookingNoteTemplate(string PropertyKey, string BookingKey, BookingNoteAudience Audience, string Text, string Scenario);

public sealed record DemoStayJourneyTemplate(int BlockedThresholdHours, IReadOnlyList<string> DisabledSteps, string Scenario);

public sealed record DemoStayJourneyBookingTemplate(string PropertyKey, string BookingKey, string BlockedReason, string Scenario);

public sealed record DemoStayTaskTemplate(string PropertyKey, string BookingKey, string Type, string Scenario);

public sealed record DemoCheckinQueueTemplate(
    string PropertyKey,
    string BookingKey,
    CheckinQueueFilter Filter,
    CheckinCaseKind? CaseKind,
    string? CaseReason,
    string? Alert,
    string Scenario);

public sealed record DemoOwnerBookingNetTemplate(
    string PropertyKey,
    string BookingKey,
    string OwnerName,
    decimal SharePercent,
    decimal Stay,
    decimal ChannelCommission,
    decimal AgencyCommission,
    decimal Costs,
    string Scenario);

public sealed record DemoPaymentLinkTemplate(string PropertyKey, string BookingKey, decimal Amount, string Description, string Scenario);

public sealed record DemoPropertyGroupTemplate(string Name, string Color, int SortOrder, string Scenario);

public sealed record DemoPlannerIdentityTemplate(string PropertyKey, string ShortCode, string PlannerName, string GroupName, string Scenario);

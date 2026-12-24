using Casazen.Core.Bookings.Enums;
using Casazen.Core.Bookings.Services;
using Casazen.Core.CheckIn.Services;
using Casazen.Core.Properties.Enums;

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

    public static IReadOnlyList<DemoAccessFieldTemplate> AccessFieldExamples { get; } =
    [
        new("villa-lago", "codice_portone", "Codice del portone (TEST)", AccessFieldType.Secret, AccessFieldVisibility.VerifiedGuest, "TEST4821",
            Scenario.PropertyAccessFields),
        new("villa-lago", "rete_wifi", "Rete Wi-Fi (TEST)", AccessFieldType.Text, AccessFieldVisibility.Public, "CasaZen TEST Villa Lago",
            Scenario.PropertyAccessFields),
        new("villa-lago", "istruzioni_parcheggio", "Istruzioni per il parcheggio (TEST)", AccessFieldType.Link, AccessFieldVisibility.Public,
            "https://example.com/parcheggio-test", Scenario.PropertyAccessFields),
        new("villa-lago", "contatore_luce", "Numero del contatore (TEST)", AccessFieldType.Number, AccessFieldVisibility.Internal, "123456",
            Scenario.PropertyAccessFields),
    ];

    public static IReadOnlyList<DemoOwnerBookingNetTemplate> OwnerBookingNetExamples { get; } =
    [
        new("villa-lago", "arrivo", "TEST Proprietario Lago", 100m, 1050m, -186m, -172.80m, -60m, Scenario.OwnerBookingNet),
    ];

    public static IReadOnlyList<DemoStayTermsTemplate> StayTermsExamples { get; } =
    [
        new("villa-lago", "arrivo", "intermedia", "DE", Scenario.BookingStayTerms),
    ];

    public static IReadOnlyList<DemoFiscalLineTemplate> FiscalLineExamples { get; } =
    [
        new("villa-lago", "arrivo", BookingMoneyLineKind.Stay, BookingLineFiscalState.Issued, "TEST-RIC-2026-001", Scenario.BookingMoneyFiscal),
        new("villa-lago", "arrivo", BookingMoneyLineKind.Cleaning, BookingLineFiscalState.ToIssue, null, Scenario.BookingMoneyFiscal),
    ];

    public static IReadOnlyList<DemoBookingChargeTemplate> BookingChargeExamples { get; } =
    [
        new("villa-lago", "arrivo", "Late check-out TEST", 30m, true, Scenario.BookingCharges),
        new("villa-lago", "arrivo", "Noleggio biciclette TEST", 24m, false, Scenario.BookingCharges),
    ];

    public static IReadOnlyList<DemoOwnerNetAdjustmentTemplate> OwnerNetAdjustmentExamples { get; } =
    [
        new("villa-lago", "arrivo", "Sostituzione lampadina TEST", 12m, true, Scenario.OwnerNetAdjustment),
        new("villa-lago", "arrivo", "Riparazione persiana TEST", 40m, false, Scenario.OwnerNetAdjustment),
    ];

    public static DemoInboxCountsTemplate InboxCountsExample { get; } = new(GuestThreads: 3, Unread: 2, ToRespond: 1, Reviews: 1, Suppliers: 1, Scenario.InboxCounts);

    public static IReadOnlyList<DemoDashboardMoneyTemplate> DashboardMoneyExamples { get; } =
    [
        new("villa-lago", "arrivo", "EUR", 350m, 350m, Scenario.DashboardMoney),
    ];

    public static IReadOnlyList<DemoPaymentReminderTemplate> PaymentReminderExamples { get; } =
    [
        new("villa-lago", "arrivo", HoursSinceLastLink: 13, Scenario.PaymentReminder),
    ];

    public static IReadOnlyList<DemoGuestSlotTemplate> GuestSlotExamples { get; } =
    [
        new("villa-lago", "arrivo", ExpectedGuests: 3, "Giulia", "Bianchi", "IDENT", "TESTAB1234", Scenario.BookingGuestSlots),
    ];

    public static IReadOnlyList<DemoBookingMoveTemplate> BookingMoveExamples { get; } =
    [
        new("villa-lago", "arrivo", "appartamento-brera", Scenario.BookingMove),
    ];
}

public sealed record DemoAccessFieldTemplate(
    string PropertyKey, string Key, string Label, AccessFieldType Type, AccessFieldVisibility Visibility, string Value, string Scenario);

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

public sealed record DemoFiscalLineTemplate(
    string PropertyKey, string BookingKey, BookingMoneyLineKind Line, BookingLineFiscalState State, string? DocumentNumber, string Scenario);

public sealed record DemoBookingChargeTemplate(string PropertyKey, string BookingKey, string Name, decimal Amount, bool Settled, string Scenario);

public sealed record DemoOwnerNetAdjustmentTemplate(string PropertyKey, string BookingKey, string Description, decimal Amount, bool Posted, string Scenario);

public sealed record DemoInboxCountsTemplate(int GuestThreads, int Unread, int ToRespond, int Reviews, int Suppliers, string Scenario);

public sealed record DemoDashboardMoneyTemplate(string PropertyKey, string BookingKey, string Currency, decimal Revenue, decimal ToCollect, string Scenario);

public sealed record DemoPaymentReminderTemplate(string PropertyKey, string BookingKey, int HoursSinceLastLink, string Scenario);

public sealed record DemoGuestSlotTemplate(
    string PropertyKey, string BookingKey, int ExpectedGuests, string FirstName, string LastName, string DocumentType, string DocumentNumber, string Scenario);

public sealed record DemoBookingMoveTemplate(string PropertyKey, string BookingKey, string TargetPropertyKey, string Scenario);

public sealed record DemoStayTermsTemplate(string PropertyKey, string BookingKey, string CancellationPolicySlug, string GuestCountry, string Scenario);

public sealed record DemoPaymentLinkTemplate(string PropertyKey, string BookingKey, decimal Amount, string Description, string Scenario);

public sealed record DemoPropertyGroupTemplate(string Name, string Color, int SortOrder, string Scenario);

public sealed record DemoPlannerIdentityTemplate(string PropertyKey, string ShortCode, string PlannerName, string GroupName, string Scenario);

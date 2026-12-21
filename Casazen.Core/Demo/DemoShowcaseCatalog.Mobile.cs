using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Services;

namespace Casazen.Core.Demo;

public static partial class DemoShowcaseCatalog
{
    public static IReadOnlyList<DemoGuestSlotAlloggiatiTemplate> GuestSlotAlloggiatiExamples { get; } =
    [
        new("villa-lago", "arrivo", AlloggiatiWebStatus.DaInviare, HiddenForRole: OrgRoleCatalog.AccountantRoleKey, Scenario.GuestSlotsAlloggiati),
    ];

    public static IReadOnlyList<DemoBookingRowToCollectTemplate> BookingRowToCollectExamples { get; } =
    [
        new("villa-lago", "arrivo", Paid: 100m, Scenario.BookingRowToCollect),
    ];

    public static IReadOnlyList<DemoPaymentVoidTemplate> PaymentVoidExamples { get; } =
    [
        new("villa-lago", "arrivo", 120m, PaymentMethod.BankTransfer, "Bonifico registrato due volte (TEST)", Scenario.PaymentVoid),
    ];

    public static IReadOnlyList<DemoNotificationCenterTemplate> NotificationCenterExamples { get; } =
    [
        new(PushTypes.GuestMessage, DaysAgo: 1, ToDo: true, Scenario.NotificationCenterToDo),
        new(PushTypes.AlloggiatiOverdue, DaysAgo: 2, ToDo: true, Scenario.NotificationCenterToDo),
        new(PushTypes.NewBooking, DaysAgo: 3, ToDo: false, Scenario.NotificationCenterToDo),
    ];

    public static IReadOnlyList<DemoCompliancePlaceTemplate> CompliancePlaceExamples { get; } =
    [
        new("villa-lago", "arrivo", "VLG", Scenario.CompliancePlaces),
    ];

    public static IReadOnlyList<DemoSupplierStayCountTemplate> SupplierStayCountExamples { get; } =
    [
        new("pulizia-checkout-provata", Guests: 2, Beds: 3, Scenario.SupplierStayCounts),
    ];
}

public sealed record DemoGuestSlotAlloggiatiTemplate(
    string PropertyKey, string BookingKey, AlloggiatiWebStatus Status, string HiddenForRole, string Scenario);

public sealed record DemoBookingRowToCollectTemplate(string PropertyKey, string BookingKey, decimal Paid, string Scenario);

public sealed record DemoPaymentVoidTemplate(
    string PropertyKey, string BookingKey, decimal Amount, PaymentMethod Method, string Reason, string Scenario);

public sealed record DemoNotificationCenterTemplate(string Type, int DaysAgo, bool ToDo, string Scenario);

public sealed record DemoCompliancePlaceTemplate(string PropertyKey, string BookingKey, string ShortCode, string Scenario);

public sealed record DemoSupplierStayCountTemplate(string ServiceRequestKey, int Guests, int Beds, string Scenario);

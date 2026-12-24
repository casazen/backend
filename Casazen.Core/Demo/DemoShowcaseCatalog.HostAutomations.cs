using Casazen.Core.Routines.Enums;
using Casazen.Core.Routines.Services;

namespace Casazen.Core.Demo;

public static partial class DemoShowcaseCatalog
{
    public static IReadOnlyList<DemoHostAutomationTemplate> HostAutomationExamples { get; } =
    [
        new(HostAutomationKind.Balances, HostAutomationMode.Automatic, 3, Scenario.HostAutomations),
        new(HostAutomationKind.GuestDocuments, HostAutomationMode.Automatic, 3, Scenario.HostAutomations),
        new(HostAutomationKind.OwnerDocuments, HostAutomationMode.Prepare, 30, Scenario.HostAutomations),
        new(HostAutomationKind.BookingRequests, HostAutomationMode.Prepare, 0, Scenario.HostAutomations),
    ];

    public static IReadOnlyList<DemoBookingRequestTemplate> BookingRequestExamples { get; } =
    [
        new("Ospite Test Uno", new BookingRequestFacts(true, 480m, 480m, 5m), true, Scenario.HostAutomations),
        new("Ospite Test Due", new BookingRequestFacts(true, 320m, 320m, null), false, Scenario.HostAutomations),
        new("Ospite Test Tre", new BookingRequestFacts(false, 260m, 260m, 4.5m), false, Scenario.HostAutomations),
    ];
}

public sealed record DemoHostAutomationTemplate(HostAutomationKind Kind, HostAutomationMode Mode, int DaysBefore, string Scenario);

public sealed record DemoBookingRequestTemplate(string GuestName, BookingRequestFacts Facts, bool Recommended, string Scenario);

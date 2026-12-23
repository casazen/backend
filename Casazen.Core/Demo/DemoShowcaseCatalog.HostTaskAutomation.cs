namespace Casazen.Core.Demo;

public static partial class DemoShowcaseCatalog
{
    // Features:HostTaskAutomation: the houses with a usual cleaner get the cleaning of each departure without a request of the host, and the receipts of the
    // stays already arrived are looked for by CasaZen. The demo keeps no account of the police portal, so no receipt is ever downloaded for it.
    public static IReadOnlyList<DemoHostTaskAutomationTemplate> HostTaskAutomationExamples { get; } =
    [
        new("villa-lago", "partenza-oggi-test", DemoAutomatedTask.UsualCleaning, Scenario.HostTaskAutomation),
        new("casa-trastevere", "checkin-arrivato", DemoAutomatedTask.UsualCleaning, Scenario.HostTaskAutomation),
        new("casa-trastevere", "checkin-arrivato", DemoAutomatedTask.AlloggiatiReceipt, Scenario.HostTaskAutomation),
    ];
}

public enum DemoAutomatedTask
{
    UsualCleaning,
    AlloggiatiReceipt,
}

public sealed record DemoHostTaskAutomationTemplate(string PropertyKey, string BookingKey, DemoAutomatedTask Task, string Scenario);

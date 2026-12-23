using Casazen.Core.Owners.Contracts;
using Casazen.Core.Properties.Contracts;

namespace Casazen.Core.Demo;

public static partial class DemoShowcaseCatalog
{
    public static DemoPropertyStartingValuesTemplate PropertyStartingValuesExample { get; } = new(
        new PropertyStartingSheet(new TimeOnly(15, 0), new TimeOnly(10, 0), new TimeOnly(22, 0), 200m, 60m, null),
        new PropertyStartingPricing(2, 10m, 5m, 15m, 30m, 15m),
        "cleaningFee",
        "60",
        ["villa-lago", "casa-trastevere"],
        Scenario.PropertyStartingValues);

    public static IReadOnlyList<DemoBookingLabelTemplate> BookingLabelExamples { get; } =
    [
        new("Famiglia TEST", "#1A7F5A", "villa-lago", "partenza-oggi-test", Scenario.BookingLabels),
        new("Cliente abituale TEST", "#7A3E9D", "casa-trastevere", "checkin-arrivato", Scenario.BookingLabels),
    ];

    public static DemoOwnerPortalVisibilityTemplate OwnerPortalVisibilityExample { get; } =
        new(OwnerPortalSettings.Default with { AllowMessages = false }, Scenario.OwnerPortalVisibility);
}

public sealed record DemoPropertyStartingValuesTemplate(
    PropertyStartingSheet Sheet,
    PropertyStartingPricing Pricing,
    string BulkField,
    string BulkValue,
    IReadOnlyList<string> BulkPropertyKeys,
    string Scenario);

public sealed record DemoBookingLabelTemplate(string Name, string Color, string PropertyKey, string BookingKey, string Scenario);

public sealed record DemoOwnerPortalVisibilityTemplate(OwnerPortalSettings Settings, string Scenario);

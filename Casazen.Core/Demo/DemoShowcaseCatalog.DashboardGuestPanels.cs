using Casazen.Core.TouristTax.Enums;

namespace Casazen.Core.Demo;

public static partial class DemoShowcaseCatalog
{
    public static IReadOnlyList<DemoTouristTaxRefundTemplate> TouristTaxRefundExamples { get; } =
    [
        new("Greta Lindqvist TEST", CollectedOnline: 12.00m, Owed: 9.00m, Refund: 3.00m, TouristTaxRefundMethod.Card, Scenario.DashboardGuestPanels),
        new("Omar Haddad TEST", CollectedOnline: 18.00m, Owed: 12.00m, Refund: 6.00m, TouristTaxRefundMethod.Cash, Scenario.DashboardGuestPanels),
    ];
}

public sealed record DemoTouristTaxRefundTemplate(
    string GuestName, decimal CollectedOnline, decimal Owed, decimal Refund, TouristTaxRefundMethod Method, string Scenario);

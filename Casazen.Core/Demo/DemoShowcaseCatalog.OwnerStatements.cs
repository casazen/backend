namespace Casazen.Core.Demo;

public static partial class DemoShowcaseCatalog
{
    // Template only (Features:OwnerMonthlyStatement): one statement of the owner for the month across its two houses. The euro house carries the stay of
    // OwnerBookingNetExamples and the intervention paid by the owner; the Swiss flat stays in francs, never added to the euros. The transfer is after the withholding.
    public static IReadOnlyList<DemoOwnerMonthlyStatementTemplate> OwnerMonthlyStatementExamples { get; } =
    [
        new("TEST Proprietario Lago", "villa-lago", "EUR", BookingsNet: 631.20m, InterventionKey: "intervento-proprietario-in-distinta", Expenses: -120m,
            Withholding: 132.55m, Transferred: 378.65m, BookedNights: 7, OwnStayNights: 3, Scenario.OwnerMonthlyStatement),
        new("TEST Proprietario Lago", SwissFlatKey, "CHF", BookingsNet: 410m, InterventionKey: null, Expenses: 0m,
            Withholding: 0m, Transferred: 410m, BookedNights: 5, OwnStayNights: 0, Scenario.OwnerMonthlyStatement),
    ];
}

public sealed record DemoOwnerMonthlyStatementTemplate(
    string OwnerName,
    string PropertyKey,
    string Currency,
    decimal BookingsNet,
    string? InterventionKey,
    decimal Expenses,
    decimal Withholding,
    decimal Transferred,
    int BookedNights,
    int OwnStayNights,
    string Scenario);

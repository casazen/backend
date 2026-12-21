using Casazen.Core.Search;

namespace Casazen.Core.Demo;

public static partial class DemoShowcaseCatalog
{
    // The owner overview of the stay of OwnerBookingNetExamples: the October statement paid, the November net still an estimate.
    public static IReadOnlyList<DemoOwnerPortalSummaryTemplate> OwnerPortalSummaryExamples { get; } =
    [
        new("villa-lago", "TEST Proprietario Lago", "EUR", StatementNet: 631.20m, PaidAmount: 498.65m, NextPayoutNet: 631.20m,
            MonthBookedNights: 7, MonthOwnStayNights: 3, Scenario.OwnerPortalSummary),
    ];

    public static IReadOnlyList<DemoOwnerOwnStayTemplate> OwnerOwnStayExamples { get; } =
    [
        new("villa-lago", "TEST Proprietario Lago", ArrivalInDays: 12, Nights: 3, Scenario.OwnerPortalOwnStays),
    ];

    public static IReadOnlyList<DemoOwnerDocumentReadTemplate> OwnerDocumentReadExamples { get; } =
    [
        new("Mandato di gestione TEST", "DOCUMENTO DI TEST", "downloaded", Scenario.OwnerDocumentReads),
        new("Certificato APE TEST", "DOCUMENTO DI TEST", "read", Scenario.OwnerDocumentReads),
        new("Polizza assicurativa TEST", "DOCUMENTO DI TEST", "new", Scenario.OwnerDocumentReads),
    ];

    public static IReadOnlyList<DemoSupplierSearchTemplate> SupplierSearchExamples { get; } =
    [
        new("pulizie-express", "Agenzia", SearchTypes.SupplierClient, Scenario.SupplierSearchCatalog),
        new("pulizie-express", "Pulizia", SearchTypes.SupplierService, Scenario.SupplierSearchCatalog),
    ];

    public static IReadOnlyList<DemoSupplierSettingsChangeTemplate> SupplierSettingsChangeExamples { get; } =
    [
        new("pulizie-express", DaysAgo: 3, Scenario.SupplierSettingsLastChange),
    ];
}

public sealed record DemoOwnerPortalSummaryTemplate(
    string PropertyKey,
    string OwnerName,
    string Currency,
    decimal StatementNet,
    decimal PaidAmount,
    decimal NextPayoutNet,
    int MonthBookedNights,
    int MonthOwnStayNights,
    string Scenario);

public sealed record DemoOwnerOwnStayTemplate(string PropertyKey, string OwnerName, int ArrivalInDays, int Nights, string Scenario);

public sealed record DemoOwnerDocumentReadTemplate(string Title, string FileText, string ReaderState, string Scenario);

public sealed record DemoSupplierSearchTemplate(string SupplierKey, string Term, string ResultType, string Scenario);

public sealed record DemoSupplierSettingsChangeTemplate(string SupplierKey, int DaysAgo, string Scenario);

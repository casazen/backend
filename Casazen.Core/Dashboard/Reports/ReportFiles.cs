namespace Casazen.Core.Dashboard.Reports;

public sealed record ReportFilesView(
    decimal? TouristTaxOwed,
    int TaxableNights,
    decimal? TouristTaxPaid,
    decimal? TouristTaxToPay,
    decimal Withheld,
    decimal? PreviousWithheld,
    bool TouristTaxHidden);

public static class ReportFileRules
{
    public static decimal ToPay(decimal owed, decimal paid) => Math.Max(0m, ReportMath.Money(owed - paid));
}

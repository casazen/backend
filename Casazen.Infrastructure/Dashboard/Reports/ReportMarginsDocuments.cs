using Casazen.Core.Dashboard.Reports;
using Casazen.Core.Utilities;

namespace Casazen.Infrastructure.Dashboard.Reports;

public static class ReportMarginsDocuments
{
    public const string Title = "Margine per casa";

    public static ReportTable Table(ReportSuiteContext context, ReportMarginsView view)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(view);

        var days = ReportPeriod.Of(context.Period);
        var forecast = view.Months is { Open.Count: > 0 } months ? $" (previsione per {months.Open.Count} mesi non ancora chiusi)" : string.Empty;
        var table = new ReportTable(
            $"{Title}, dal {days.From:dd/MM/yyyy} al {days.To:dd/MM/yyyy}{forecast}",
            [
                "Immobile", $"Ricavi ({context.Currency})", $"Commissioni ai canali ({context.Currency})", $"Pulizie e interventi ({context.Currency})",
                $"Al proprietario ({context.Currency})", $"All'agenzia ({context.Currency})", "Margine (%)",
            ]);
        foreach (var row in view.Rows)
            Add(table, row.PropertyName, row.Amounts);
        Add(table, "Totale", view.Total.Amounts);
        return table;
    }

    public static byte[] Csv(ReportSuiteContext context, ReportMarginsView view) => CsvWriter.Write([Table(context, view)]);

    public static byte[] Xlsx(ReportSuiteContext context, ReportMarginsView view) => XlsxWriter.Write([new ReportSheet(Title, Table(context, view))]);

    private static void Add(ReportTable table, string name, ReportMarginAmounts amounts) => table.Add(
        name,
        ReportCell.Money(amounts.Revenue),
        ReportCell.Money(amounts.ChannelCosts),
        ReportCell.Money(amounts.ServiceCosts),
        ReportCell.Money(amounts.ToOwners),
        ReportCell.Money(amounts.ToAgency),
        ReportCell.Percent(amounts.Margin));
}

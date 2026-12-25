using System.Globalization;
using Casazen.Core.Documents;
using Casazen.Core.Owners.Contracts;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Agents;

namespace Casazen.Infrastructure.Owners.Services;

public sealed class OwnerPaymentsReportService(IOwnerMonthlyStatementService statements, IPdfDocumentRenderer pdf) : IOwnerPaymentsReportService
{
    private static readonly CultureInfo Italian = CultureInfo.GetCultureInfo("it-IT");

    public async Task<OwnerReportFile> BuildAsync(Guid orgId, OwnerPaymentsReportRequest request, string? language, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        string Text(string key) => ManagementAgentTexts.Get($"OwnerReport{key}", language);

        var months = new List<OwnerMonthlyStatement>();
        if (request.OwnerId is { } owner && request.Parts.Any(part => part != OwnerReportPart.Payments))
        {
            foreach (var month in request.Months())
                months.Add(await statements.GetStatementAsync(orgId, owner, month.Year, month.Month, OwnerStatementAudience.Agency, null, ct));
        }

        var sheets = new List<ReportSheet>();
        foreach (var part in request.Parts)
        {
            var title = $"{Text(part.ToString())}, {Period(request)}";
            sheets.Add(new ReportSheet(Text(part.ToString()), part switch
            {
                OwnerReportPart.Payments => Payments(await statements.GetPayoutScheduleAsync(orgId, request.From, request.LastDay, request.OwnerId, ct), title, Text),
                OwnerReportPart.Months => Months(months, title, Text),
                OwnerReportPart.Stays => Stays(months, title, Text),
                _ => Costs(months, title, Text),
            }));
        }

        var name = $"casazen-{Text("FileName")}-{OwnerPaymentsReportRequest.Month(request.From)}{(request.To == request.From ? string.Empty : $"-{OwnerPaymentsReportRequest.Month(request.To)}")}";
        return request.Format switch
        {
            OwnerReportFormat.Csv => new OwnerReportFile(CsvWriter.Write([.. sheets.Select(sheet => sheet.Table)]), "text/csv", $"{name}.csv"),
            OwnerReportFormat.Pdf => new OwnerReportFile(pdf.Render(Document(sheets, Text, language)), "application/pdf", $"{name}.pdf"),
            _ => new OwnerReportFile(XlsxWriter.Write(sheets), XlsxWriter.ContentType, $"{name}.xlsx"),
        };
    }

    private static ReportTable Payments(OwnerPayoutSchedule schedule, string title, Func<string, string> text)
    {
        var table = new ReportTable(title, [text("Date"), text("Owner"), text("StatementMonth"), text("State"), text("Currency"), text("Gross"), text("Withholding"), text("Net"), text("Reference")]);
        foreach (var row in schedule.Rows)
        {
            table.Add(
                ReportCell.Date(row.Date), row.OwnerName, MonthOf(row.StatementYear, row.StatementMonth), text($"State{row.State}"), row.Currency,
                ReportCell.Money(row.Gross), ReportCell.Money(row.Withholding), ReportCell.Money(row.Net), row.Reference);
        }

        foreach (var total in schedule.Rows.GroupBy(row => row.Currency, StringComparer.Ordinal).OrderBy(group => group.Key, StringComparer.Ordinal))
        {
            table.Add(
                text("Total"), ReportCell.Empty, ReportCell.Empty, ReportCell.Empty, total.Key,
                ReportCell.Money(total.Sum(row => row.Gross)), ReportCell.Money(total.Sum(row => row.Withholding)), ReportCell.Money(total.Sum(row => row.Net)), ReportCell.Empty);
        }

        return table;
    }

    private static ReportTable Months(IReadOnlyList<OwnerMonthlyStatement> months, string title, Func<string, string> text)
    {
        var table = new ReportTable(
            title,
            [
                text("Month"), text("Status"), text("Currency"), text("Stay"), text("ChannelCommission"), text("AgencyCommission"), text("StayCosts"), text("Expenses"), text("Adjustments"), text("OwnerNet"),
                text("Withholding"),
            ]);
        foreach (var month in months)
        {
            foreach (var total in month.Totals)
            {
                table.Add(
                    MonthOf(month.Year, month.Month), text($"Status{month.Status}"), total.Currency, ReportCell.Money(total.Stay), ReportCell.Money(total.ChannelCommission), ReportCell.Money(total.AgencyCommission),
                    ReportCell.Money(total.Costs), ReportCell.Money(total.Expenses), ReportCell.Money(total.Adjustments), ReportCell.Money(total.OwnerNet), ReportCell.Money(total.Withholding));
            }
        }

        return table;
    }

    private static ReportTable Stays(IReadOnlyList<OwnerMonthlyStatement> months, string title, Func<string, string> text)
    {
        var table = new ReportTable(
            title, [text("Month"), text("House"), text("Booking"), text("Arrival"), text("Departure"), text("Nights"), text("Currency"), text("Stay"), text("ChannelCommission"), text("AgencyCommission"), text("StayCosts"), text("OwnerNet")]);
        foreach (var month in months)
        {
            foreach (var (house, stay) in month.Properties.SelectMany(house => house.Bookings.Select(stay => (house, stay))))
            {
                table.Add(
                    MonthOf(month.Year, month.Month), house.Name, stay.BookingRef, ReportCell.Date(stay.Arrival), ReportCell.Date(stay.Departure), stay.Nights, stay.Currency, ReportCell.Money(stay.Stay),
                    ReportCell.Money(stay.ChannelCommission), ReportCell.Money(stay.AgencyCommission), ReportCell.Money(stay.Costs), ReportCell.Money(stay.Net));
            }
        }

        return table;
    }

    private static ReportTable Costs(IReadOnlyList<OwnerMonthlyStatement> months, string title, Func<string, string> text)
    {
        var table = new ReportTable(title, [text("Date"), text("House"), text("Kind"), text("Description"), text("Reference"), text("Currency"), text("Amount")]);
        foreach (var month in months)
        {
            foreach (var (house, line) in month.Properties.SelectMany(house => house.Expenses.Select(line => ((string?)house.Name, line))).Concat(month.OwnerLines.Select(line => ((string?)null, line))))
                table.Add(ReportCell.Date(line.Date), house, text($"Line{line.Kind}"), line.Description, line.Reference, line.Currency, ReportCell.Money(line.Amount));
        }

        return table;
    }

    private static PdfDocumentContent Document(List<ReportSheet> sheets, Func<string, string> text, string? language)
    {
        var blocks = new List<PdfBlock>();
        foreach (var (_, table) in sheets)
        {
            blocks.Add(new PdfHeading(table.Title));
            blocks.Add(table.Rows.Count == 0
                ? new PdfParagraph(text("Empty"))
                : new PdfTable(
                    [.. table.Header.Select((header, column) => new PdfTableColumn(header, 1, IsNumber(table, column) ? PdfCellAlignment.Right : PdfCellAlignment.Left))],
                    [.. table.Rows.Select(row => (IReadOnlyList<string>)[.. row.Select(Written)])]));
        }

        blocks.Add(new PdfParagraph(text("Source")));
        return new PdfDocumentContent(text("Title"), blocks) { Language = string.Equals(language, "en", StringComparison.OrdinalIgnoreCase) ? "en-GB" : "it-IT" };
    }

    private static bool IsNumber(ReportTable table, int column) => table.Rows.Any(row => row[column].Kind is ReportCellKind.Decimal or ReportCellKind.Integer);

    private static string Written(ReportCell cell) => cell.Kind switch
    {
        ReportCellKind.Text => cell.TextValue ?? string.Empty,
        ReportCellKind.Integer => cell.WholeValue.ToString(CultureInfo.InvariantCulture),
        ReportCellKind.Decimal => cell.DecimalValue.ToString("#,0.00", Italian),
        ReportCellKind.Date => cell.DayValue.ToString(ReportCell.CsvDateFormat, CultureInfo.InvariantCulture),
        _ => string.Empty,
    };

    private static string Period(OwnerPaymentsReportRequest request) =>
        request.From == request.To ? MonthOf(request.From.Year, request.From.Month) : $"{MonthOf(request.From.Year, request.From.Month)} – {MonthOf(request.To.Year, request.To.Month)}";

    private static string MonthOf(int year, int month) => string.Create(CultureInfo.InvariantCulture, $"{month:00}/{year}");
}

using System.Globalization;
using Casazen.Core.Authorization;
using Casazen.Core.Dashboard.Contracts;
using Casazen.Core.Dashboard.Entities;
using Casazen.Core.Dashboard.Reports;
using Casazen.Core.Documents;
using Casazen.Infrastructure.Email.Templates;

namespace Casazen.Infrastructure.Dashboard.Reports;

public sealed record ReportEmailRequest(
    string OrganizationName, ReportPeriod Period, ReportEmailParts Parts, CultureInfo Culture, HostScope Asker, HostScope Recipient, bool OwnersHidden);

public sealed record ReportEmailPdf(string FileName, string PeriodLabel, byte[] Content);

public sealed class ReportEmailDocument(
    IReportSuiteReader reader, IReportMarginsService margins, IReportCollectionsService collections, IPdfDocumentRenderer renderer)
{
    public async Task<ReportEmailPdf?> RenderAsync(ReportEmailRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        // The report never tells its reader more than either of the two people could see in the app.
        var asked = await OpenAsync(request.Asker, request.Period, [], null, cancellationToken);
        var readable = await OpenAsync(request.Recipient, request.Period, [], null, cancellationToken);
        var shared = asked.Choices.Select(p => p.Id).Intersect(readable.Choices.Select(p => p.Id)).ToList();
        if (shared.Count == 0)
            return null;

        var opened = await OpenAsync(request.Recipient, request.Period, shared, null, cancellationToken);
        var label = PeriodLabel(request.Period, request.Culture);
        var blocks = new List<PdfBlock> { new PdfParagraph(request.OrganizationName, Bold: true), new PdfParagraph(label) };
        foreach (var currency in opened.Currencies)
        {
            var context = ReportMath.SameCurrency(currency, opened.Currency)
                ? opened
                : await OpenAsync(request.Recipient, request.Period, shared, currency, cancellationToken);
            await AddAsync(blocks, request, context, opened.Currencies.Count > 1, cancellationToken);
        }

        var pdf = renderer.Render(new PdfDocumentContent(Text("ReportEmail_Pdf_Title", request.Culture), blocks) { Language = request.Culture.Name });
        return new ReportEmailPdf($"casazen-report_{request.Period.From:yyyy-MM-dd}_{request.Period.To:yyyy-MM-dd}.pdf", label, pdf);
    }

    public static string PeriodLabel(ReportPeriod period, CultureInfo culture) => string.Format(
        culture,
        Text("ReportEmail_Pdf_Period", culture),
        period.From.ToString("d MMMM yyyy", culture),
        period.To.ToString("d MMMM yyyy", culture));

    private Task<ReportSuiteContext> OpenAsync(
        HostScope scope, ReportPeriod period, IReadOnlyList<Guid> propertyIds, string? currency, CancellationToken cancellationToken) =>
        reader.OpenAsync(scope, new ReportSuiteQuery(period.From, period.To, ReportComparison.None, propertyIds, currency), cancellationToken);

    private async Task AddAsync(
        List<PdfBlock> blocks, ReportEmailRequest request, ReportSuiteContext context, bool nameCurrency, CancellationToken cancellationToken)
    {
        var culture = request.Culture;
        string Money(decimal? amount) => amount is { } value ? $"{value.ToString("N2", culture)} {context.Currency}" : "–";
        string Percent(decimal? share) => share is { } value ? value.ToString("P1", culture) : "–";
        string Heading(string key) => nameCurrency ? $"{Text(key, culture)} ({context.Currency})" : Text(key, culture);

        if (request.Parts.HasFlag(ReportEmailParts.Overview))
        {
            var figures = StayNights.FiguresOf(
                await reader.StaysAsync(context, context.Period, cancellationToken),
                await reader.NightsAsync(context, context.Period, cancellationToken),
                context.Period.From,
                context.Period.To);
            blocks.Add(new PdfHeading(Heading("ReportEmail_Pdf_Overview")));
            blocks.Add(new PdfTable(
                [new(Text("ReportEmail_Pdf_Measure", culture), 2), new(Text("ReportEmail_Pdf_Value", culture), 1, PdfCellAlignment.Right)],
                [
                    [Text("ReportEmail_Pdf_Revenue", culture), Money(figures.Revenue)],
                    [Text("ReportEmail_Pdf_Occupancy", culture), Percent(figures.OccupancyRate)],
                    [Text("ReportEmail_Pdf_Adr", culture), Money(figures.Adr)],
                    [Text("ReportEmail_Pdf_RevPar", culture), Money(figures.RevPar)],
                    [Text("ReportEmail_Pdf_Stays", culture), figures.StayCount.ToString(culture)],
                ]));
        }

        if (request.Parts.HasFlag(ReportEmailParts.Margins))
        {
            var view = await margins.GetAsync(context, request.OwnersHidden, cancellationToken);
            blocks.Add(new PdfHeading(Heading("ReportEmail_Pdf_Margins")));
            if (view.Months is { Open.Count: > 0 } && !request.OwnersHidden)
                blocks.Add(new PdfParagraph(Text("ReportEmail_Pdf_Forecast", culture)));
            blocks.Add(MarginsTable(view, request.OwnersHidden, culture, Money, Percent));
        }

        if (request.Parts.HasFlag(ReportEmailParts.Collections))
        {
            var overdue = (await collections.GetAsync(context, cancellationToken)).Balances.Where(b => b.DaysOverdue > 0).ToList();
            blocks.Add(new PdfHeading(Heading("ReportEmail_Pdf_Collections")));
            blocks.Add(overdue.Count == 0
                ? new PdfParagraph(Text("ReportEmail_Pdf_NoCollections", culture))
                : new PdfTable(
                    [
                        new(Text("ReportEmail_Pdf_Booking", culture), 1.2),
                        new(Text("ReportEmail_Pdf_Property", culture), 2),
                        new(Text("ReportEmail_Pdf_CheckOut", culture), 1.2),
                        new(Text("ReportEmail_Pdf_DaysOverdue", culture), 1, PdfCellAlignment.Right),
                        new(Text("ReportEmail_Pdf_Amount", culture), 1.3, PdfCellAlignment.Right),
                    ],
                    overdue.Select(b => (IReadOnlyList<string>)
                    [
                        b.BookingCode, b.PropertyName, b.CheckOut.ToString("d", culture), b.DaysOverdue.ToString(culture), Money(b.Amount),
                    ]).ToList()));
        }
    }

    private static PdfTable MarginsTable(
        ReportMarginsView view, bool ownersHidden, CultureInfo culture, Func<decimal?, string> money, Func<decimal?, string> percent)
    {
        var columns = new List<PdfTableColumn>
        {
            new(Text("ReportEmail_Pdf_Property", culture), 2),
            new(Text("ReportEmail_Pdf_Revenue", culture), 1.3, PdfCellAlignment.Right),
            new(Text("ReportEmail_Pdf_Channels", culture), 1.3, PdfCellAlignment.Right),
            new(Text("ReportEmail_Pdf_Services", culture), 1.3, PdfCellAlignment.Right),
        };
        if (!ownersHidden)
        {
            columns.Add(new(Text("ReportEmail_Pdf_Owners", culture), 1.3, PdfCellAlignment.Right));
            columns.Add(new(Text("ReportEmail_Pdf_Agency", culture), 1.3, PdfCellAlignment.Right));
            columns.Add(new(Text("ReportEmail_Pdf_Margin", culture), 0.9, PdfCellAlignment.Right));
        }

        IReadOnlyList<string> Row(string name, ReportMarginAmounts amounts)
        {
            var cells = new List<string> { name, money(amounts.Revenue), money(amounts.ChannelCosts), money(amounts.ServiceCosts) };
            if (!ownersHidden)
                cells.AddRange([money(amounts.ToOwners), money(amounts.ToAgency), percent(amounts.Margin)]);
            return cells;
        }

        return new PdfTable(columns, [.. view.Rows.Select(r => Row(r.PropertyName, r.Amounts)), Row(Text("ReportEmail_Pdf_Total", culture), view.Total.Amounts)]);
    }

    private static string Text(string key, CultureInfo culture) => EmailTexts.Get(key, culture);
}

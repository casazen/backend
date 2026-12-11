using System.Globalization;
using Casazen.Core.Documents;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Documents;
using DocumentKind = Casazen.Core.Entities.Enums.FiscalDocumentKind;

namespace Casazen.Infrastructure.Services;

/// <summary>
/// The owner invoice laid out like the invoices of the property management software agencies move from: the company with its logo, the document in boxes (type,
/// number, date, payment, period, e-invoicing, bank), the lines with their taxable amount and VAT, and a foot with the notes, the VAT summary and the totals.
/// The amounts and the VAT are the stored ones of the document; only the layout differs from <see cref="FiscalDocumentPdfs"/>.
/// </summary>
public static class OwnerInvoiceBoxedPdf
{
    internal static async Task<PdfDocumentContent> ContentAsync(
        AppDbContext db, FiscalDocument document, FiscalIssuerSnapshot issuer, IDocumentTexts texts, string language,
        FiscalDocument? credited, string? propertyName, bool boxed, DocumentLogoReader? logos, CancellationToken ct)
    {
        var settlement = (await OwnerInvoiceSettlementReader.ReadAsync(db, [document], ct)).GetValueOrDefault(document.Id);
        var standard = FiscalDocumentPdfs.Pdf(document, issuer, texts, language, credited, propertyName, settlement);
        if (!boxed)
            return standard;

        var logo = logos is null ? null : await logos.ReadAsync(issuer.LogoUrl, ct);
        return Pdf(document, issuer, texts, language, credited, settlement, logo, standard.QrBill, standard.Watermark);
    }

    public static PdfDocumentContent Pdf(
        FiscalDocument document,
        FiscalIssuerSnapshot issuer,
        IDocumentTexts texts,
        string language,
        FiscalDocument? credited,
        OwnerInvoiceSettlement? settlement,
        byte[]? logo,
        PdfSwissQrBill? qrBill,
        string? watermark)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(issuer);
        ArgumentNullException.ThrowIfNull(texts);

        string T(string key, params object[] args) => texts.Get(key, language, args);
        string Money(decimal amount) => OwnerPayoutSlipService.Money(amount, document.Currency, language);

        var kind = FiscalDocumentPdfs.KindLabel(document.Kind, texts, language);
        var title = document.Number is { Length: > 0 } number ? T("FiscalDocPdfTitle", kind, number) : T("FiscalDocPdfTitleDraft", kind);
        var offset = settlement?.State == OwnerInvoiceSettlements.Offset;
        var period = FiscalDocumentPdfs.OwnerInvoicePeriodLabel(document) ?? string.Empty;
        var electronic = string.Join(" · ", new[] { document.RecipientSdiCode, document.RecipientPec }.Where(t => !string.IsNullOrWhiteSpace(t)));

        var boxes = new PdfBoxGrid(
        [
            [new PdfBox(T("OwnerInvoiceBoxType"), kind.ToUpper(CultureInfo.InvariantCulture), 2), new PdfBox(T("OwnerInvoiceBoxNumber"), document.Number ?? "—", 2),
                new PdfBox(T("OwnerInvoiceBoxDate"), document.IssueDate is { } day ? day.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture) : "—", 2)],
            [new PdfBox(T("OwnerInvoiceBoxPayment"), offset ? T("OwnerInvoicePaymentOffset") : T("OwnerInvoicePaymentTransfer"), 3), new PdfBox(T("OwnerInvoiceBoxPeriod"), period, 3)],
            [new PdfBox(T("OwnerInvoiceBoxBooking"), "—", 6)],
        ])
        {
            SideLines = [.. FiscalDocumentPdfs.RecipientLines(document, texts, language)],
            SidePrefix = T("OwnerInvoiceRecipientPrefix"),
        };

        var references = new PdfBoxGrid(
        [
            [new PdfBox(T("OwnerInvoiceBoxElectronic"), string.IsNullOrEmpty(electronic) ? "—" : electronic, 6)],
            [new PdfBox(T("OwnerInvoiceBoxBank"), issuer.BankReference ?? string.Empty, 6)],
        ]);

        var lines = document.Lines.OrderBy(l => l.LineNumber).ToList();
        var summary = FiscalDocumentTotals.SummaryOf(FiscalDocumentService.AmountsOf(document), document.VatAmount);
        var lineVat = VatByLine(lines, summary);
        var table = new PdfTable(
            [
                new PdfTableColumn(T("OwnerInvoiceColDescription"), 4.2),
                new PdfTableColumn(T("OwnerInvoiceColUnitPrice"), 1.3, PdfCellAlignment.Right),
                new PdfTableColumn(T("OwnerInvoiceColQuantity"), 0.6, PdfCellAlignment.Right),
                new PdfTableColumn(T("OwnerInvoiceColTaxable"), 1.3, PdfCellAlignment.Right),
                new PdfTableColumn(T("OwnerInvoiceColVat"), 0.8, PdfCellAlignment.Right),
                new PdfTableColumn(T("OwnerInvoiceColTotal"), 1.3, PdfCellAlignment.Right),
            ],
            lines.Select(l => (IReadOnlyList<string>)
                [
                    l.Description,
                    Money(l.UnitPrice),
                    l.Quantity.ToString("0.##", DocumentLanguages.CultureOf(language)),
                    Money(l.TotalPrice),
                    l.VatRatePercent.ToString("0.##", DocumentLanguages.CultureOf(language)) + "%",
                    Money(l.TotalPrice + lineVat[l.LineNumber]),
                ])
                .ToList())
        {
            Style = PdfTableStyle.InvoiceItems,
        };

        var exempt = lines.Where(l => l.VatRatePercent == 0m).Sum(l => l.TotalPrice);
        var due = settlement?.AmountDue ?? document.Total;
        var totals = new List<PdfTotalLine>
        {
            new(T("OwnerInvoiceTotalTaxable"), Money(document.TaxableBase - exempt)),
            new(T("OwnerInvoiceTotalVat"), Money(document.VatAmount)),
            new(T("OwnerInvoiceTotalExempt"), Money(exempt)),
        };
        if (document.StampDuty > 0m)
            totals.Add(new PdfTotalLine(T("FiscalDocPdfStampDuty"), Money(document.StampDuty)));
        totals.Add(new PdfTotalLine(T("OwnerInvoiceTotalDocument"), Money(document.Total), Emphasis: true));
        if (document.Kind != DocumentKind.CreditNote)
        {
            totals.Add(new PdfTotalLine(T("OwnerInvoiceTotalPaid"), Money(document.Total - due)));
            totals.Add(new PdfTotalLine(T("OwnerInvoiceTotalDue"), Money(due), Emphasis: true));
        }

        var notes = new List<string>();
        if (credited is not null)
            notes.Add(T("FiscalDocPdfCredits", credited.Number ?? string.Empty, credited.IssueDate is { } creditedDay ? DocumentLanguages.Day(creditedDay) : string.Empty));
        if (document.StampDuty > 0m && FiscalDocumentPdfs.StampDutyLine(issuer, texts, language) is { } stamp)
            notes.Add(stamp);
        if (!string.IsNullOrEmpty(document.FatturaPaXml))
            notes.Add(T("FiscalDocPdfCourtesyCopy"));

        var footer = new PdfInvoiceFooter(
            T("OwnerInvoiceFooterNotes"),
            string.Join('\n', notes),
            T("OwnerInvoiceFooterTax"),
            [T("OwnerInvoiceFooterRate"), T("OwnerInvoiceFooterTaxable"), T("OwnerInvoiceFooterTaxAmount"), T("OwnerInvoiceFooterTotal")],
            summary.Select(s => (IReadOnlyList<string>)[FiscalDocumentPdfs.RateLabel(s.VatRatePercent, s.NatureCode, language), Money(s.TaxableAmount), Money(s.Tax), Money(s.TaxableAmount + s.Tax)]).ToList(),
            totals,
            T("OwnerInvoiceFooterPage"));

        return new PdfDocumentContent(title, [new PdfLetterhead(logo, OwnerPayoutSlipService.IssuerLines(issuer), null, null), boxes, references, table, footer])
        {
            ShowTitle = false,
            Language = DocumentLanguages.Normalize(language) == DocumentLanguages.English ? "en-GB" : "it-IT",
            Watermark = watermark,
            QrBill = qrBill,
        };
    }

    private static Dictionary<int, decimal> VatByLine(IReadOnlyList<FiscalDocumentLine> lines, IReadOnlyList<FiscalDocumentVatSummary> summary)
    {
        var result = lines.ToDictionary(l => l.LineNumber, l => l.VatAmount ?? FiscalDocumentTotals.Vat(l.TotalPrice, l.VatRatePercent));
        // Older issued documents kept the VAT of the rate only. Keep the rounding difference on one legacy line.
        foreach (var group in lines.Where(l => l.VatRatePercent > 0m).GroupBy(l => l.VatRatePercent))
        {
            var legacy = group.Where(l => l.VatAmount is null).OrderByDescending(l => l.TotalPrice).ThenBy(l => l.LineNumber).FirstOrDefault();
            if (legacy is not null)
                result[legacy.LineNumber] += summary.Single(s => s.VatRatePercent == group.Key).Tax - group.Sum(l => result[l.LineNumber]);
        }

        return result;
    }
}

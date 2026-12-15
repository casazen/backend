using Casazen.Core.Documents;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Services;
using Casazen.Infrastructure.Documents;
using Casazen.Infrastructure.Services;
using Casazen.Tests.Unit.Documents;
using Casazen.Web.Resources;
using Xunit;

namespace Casazen.Tests.Unit.Services;

public class OwnerInvoiceFormTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CompensatedInvoicePrintsItsStoredVatAndZeroDueOnOneA4Page(bool taxable)
    {
        var gross = taxable ? new decimal[] { 129.64m, 17m, 74.90m, 140m } : [306.73m];
        var rate = taxable ? 8.1m : 0m;
        var amounts = FiscalDocumentTotals.FromGross(gross.Select((value, i) =>
            new FiscalDocumentGrossLine($"Servizio {i + 1}", 1m, value, rate, null)).ToList(), null);
        var document = new FiscalDocument
        {
            Number = "TEST/1",
            Kind = FiscalDocumentKind.Invoice,
            Purpose = FiscalDocumentPurpose.OwnerInvoice,
            Currency = taxable ? "CHF" : "EUR",
            RecipientName = "TEST Proprietario",
            TaxableBase = amounts.TaxableBase,
            VatAmount = amounts.VatAmount,
            Total = amounts.Total,
            Lines = amounts.Lines.Select(l => new FiscalDocumentLine
            {
                LineNumber = l.LineNumber,
                Description = l.Description,
                Quantity = l.Quantity,
                UnitPrice = l.UnitPrice,
                TotalPrice = l.TotalPrice,
                VatRatePercent = l.VatRatePercent,
                VatAmount = l.VatAmount,
            }).ToList(),
        };

        var content = OwnerInvoiceBoxedPdf.Pdf(document, new FiscalIssuerSnapshot { LegalName = "TEST Società", CountryCode = "CH" },
            new ResxDocumentTexts(), "it", null, new OwnerInvoiceSettlement(OwnerInvoiceSettlements.Offset, 0m), null, null, null);
        var page = Assert.Single(PdfTestReader.Pages(new MigraDocPdfDocumentRenderer().Render(content)));
        Assert.InRange(page.Width, 595d, 596d);
        Assert.InRange(page.Height, 841d, 843d);
        Assert.Equal(taxable ? 334.45m : 306.73m, amounts.TaxableBase);
        Assert.Equal(taxable ? 27.09m : 0m, amounts.VatAmount);
        var totals = Assert.Single(content.Blocks.OfType<PdfInvoiceFooter>()).Totals;
        Assert.Equal(taxable ? "CHF361,54" : "€306,73", totals.Single(t => t.Label == "PAGATO").Value);
        Assert.Equal(taxable ? "CHF0,00" : "€0,00", totals.Single(t => t.Label == "TOTALE DA PAGARE").Value);
    }
}

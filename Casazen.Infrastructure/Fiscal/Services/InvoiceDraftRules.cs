using Casazen.Core.Entities.Enums;
using Casazen.Core.Regulatory;
using Casazen.Core.Services;

namespace Casazen.Infrastructure.Services;

internal static class InvoiceDraftRules
{
    internal static bool ValidShape(Guid id, PlatformRecipient recipient, PlatformDraftLine[] lines)
    {
        if (id == Guid.Empty || recipient is null || lines is null || lines.Length > 100
            || lines.Any(l => l is null || l.Description is null or { Length: > 1000 } || l.Nature is null or { Length: > 10 }))
            return false;
        var r = recipient;
        string?[] fields = [r.Name, r.Vat, r.FiscalCode, r.Street, r.Civic, r.Postal, r.City, r.Province, r.Country, r.Code, r.Pec];
        return fields.All(field => field is { Length: <= 254 });
    }

    internal static FiscalDocumentAmounts? Calculate(PlatformDraftLine[] input, FiscalLineType lineType,
        FiscalStampDutyRule? stamp, HashSet<string> errors)
    {
        var lines = new List<FiscalDocumentNetLine>();
        foreach (var line in input)
        {
            if (string.IsNullOrWhiteSpace(line.Description) || line.Description.Any(char.IsControl)
                || line.Quantity is <= 0m or >= 1_000_000_000_000m || decimal.Round(line.Quantity, 8) != line.Quantity
                || line.UnitPrice is <= 0m or >= 100_000_000_000m || decimal.Round(line.UnitPrice, 8) != line.UnitPrice
                || line.VatRate is < 0 or > 100 || decimal.Round(line.VatRate, 2) != line.VatRate)
            {
                errors.Add("lines_invalid");
                return null;
            }
            var net = Money(line.Quantity * line.UnitPrice);
            if (net is <= 0m or >= 100_000_000_000m)
            {
                errors.Add("lines_invalid");
                return null;
            }
            var nature = Text(line.Nature)?.ToUpperInvariant();
            if (line.VatRate > 0 ? nature is not null : nature is not ("N1" or "N2.1" or "N2.2" or
                "N3.1" or "N3.2" or "N3.3" or "N3.4" or "N3.5" or "N3.6" or "N4" or "N5" or
                "N6.1" or "N6.2" or "N6.3" or "N6.4" or "N6.5" or "N6.6" or "N6.7" or "N6.8" or "N6.9" or "N7"))
                errors.Add("vat_nature");
            lines.Add(new FiscalDocumentNetLine(line.Description.Trim(), line.Quantity, net, line.VatRate, nature, lineType));
        }
        if (lines.Count == 0)
        {
            errors.Add("lines_invalid");
            return null;
        }
        var result = FiscalDocumentTotals.FromNet(lines, stamp);
        // Keep the unit price entered by the operator. Recomputing it from a rounded net can lose precision.
        var details = result.Lines.Select((line, n) => line with { UnitPrice = input[n].UnitPrice }).ToArray();
        return result with { Lines = details };
    }

    internal static bool CreditFits(FatturaPaInput original, FiscalDocumentAmounts amounts, IReadOnlyList<FatturaPaInput> used)
    {
        if (used.Sum(x => x.Total) + amounts.Total > original.Total
            || used.Sum(x => x.StampDuty) + amounts.StampDuty > original.StampDuty) return false;
        foreach (var row in amounts.Summary)
        {
            bool SameRate(FiscalDocumentVatSummary s) => row.VatRatePercent == s.VatRatePercent && row.NatureCode == s.NatureCode;
            var originalGroup = original.Summary.SingleOrDefault(SameRate);
            var prior = used.SelectMany(c => c.Summary).Where(SameRate).ToList();
            if (originalGroup is null || row.TaxableAmount + prior.Sum(s => s.TaxableAmount) > originalGroup.TaxableAmount
                || row.Tax + prior.Sum(s => s.Tax) > originalGroup.Tax) return false;
        }
        return true;
    }

    private static decimal Money(decimal value) => decimal.Round(value, 2, MidpointRounding.AwayFromZero);
    internal static string? Text(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    internal static FatturaPaParty BuyerParty(PlatformRecipient buyer, HashSet<string> errors)
    {
        var country = buyer.Country.Trim().ToUpperInvariant();
        var italian = country == "IT";
        var vat = InvoiceDataFormats.NormalizeVatNumber(buyer.Vat, country);
        var fiscalCode = ItalianFiscalCode.Normalize(buyer.FiscalCode);
        if (string.IsNullOrWhiteSpace(buyer.Name) || buyer.Name.Length > 80 || (italian && vat.Length == 0 && fiscalCode.Length == 0))
            errors.Add("buyer_incomplete");
        if (vat.Length > 0 && (vat == "IT00000000000" || !InvoiceDataFormats.IsValidVatNumber(vat)
            || (italian && !vat.StartsWith("IT", StringComparison.Ordinal)))) errors.Add("buyer_vat");
        if (fiscalCode.Length > 0 && (fiscalCode == "00000000000" || !ItalianFiscalCode.IsValid(fiscalCode))) errors.Add("buyer_fiscal_code");
        var province = Text(buyer.Province)?.ToUpperInvariant();
        if (country.Length != 2 || !country.All(char.IsAsciiLetter) || string.IsNullOrWhiteSpace(buyer.Street)
            || buyer.Street.Length > 60 || buyer.Civic.Length > 8 || string.IsNullOrWhiteSpace(buyer.City) || buyer.City.Length > 60
            || (italian && (buyer.Postal.Length != 5 || !buyer.Postal.All(char.IsAsciiDigit)
                || (province != null && (province.Length != 2 || !province.All(char.IsAsciiLetter))))))
            errors.Add("buyer_address");
        var code = InvoiceDataFormats.NormalizeRecipientCode(buyer.Code);
        if (italian && code.Length > 0 && (!InvoiceDataFormats.IsValidRecipientCode(code) || code == FatturaPaXmlBuilder.ForeignRecipientCode))
            errors.Add("recipient_code");
        if (italian && Text(buyer.Pec) is { } pec && !InvoiceDataFormats.IsValidPec(pec)) errors.Add("recipient_pec");
        FatturaPaId? id = vat.Length > 2 ? new(vat[..2], vat[2..]) : italian ? null : new(country, FatturaPaParties.ForeignPrivateCode);
        return new FatturaPaParty(id, Text(fiscalCode), buyer.Name.Trim(), null, null,
            new(buyer.Street.Trim(), Text(buyer.Civic), italian ? buyer.Postal : FatturaPaParties.ForeignPostalCode,
                buyer.City.Trim(), italian ? province : null, country));
    }
}

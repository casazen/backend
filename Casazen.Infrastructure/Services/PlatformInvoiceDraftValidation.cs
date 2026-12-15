using System.Text.Json;
using System.Xml;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Regulatory;
using Casazen.Core.Services;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Services;

public sealed partial class PlatformInvoiceDraftService
{
    private sealed record Prepared(PlatformDraftView View, FatturaPaInput? Input, FiscalDocumentAmounts? Amounts);

    private static void EnsureShape(PlatformDraft draft)
    {
        if (draft.Id == Guid.Empty || draft.Recipient is null || draft.Lines is null || draft.Lines.Length > 100
            || draft.TaxReviewNote is null or { Length: > 1000 }
            || draft.Lines.Any(l => l is null || l.Description is null or { Length: > 1000 } || l.Nature is null or { Length: > 10 }))
            throw Invalid();
        var r = draft.Recipient;
        string?[] fields = [r.Name, r.Vat, r.FiscalCode, r.Street, r.Civic, r.Postal, r.City, r.Province, r.Country, r.Code, r.Pec];
        if (fields.Any(field => field is null or { Length: > 254 })) throw Invalid();
    }

    private async Task<Prepared> PrepareAsync(PlatformDraft draft, Source source, PlatformSetup setup, CancellationToken ct)
    {
        var errors = new HashSet<string>();
        var bill = source.Bill;
        var issuer = setup.Settings;
        if (!setup.IssuerReady) errors.Add("issuer_incomplete");
        var today = Today;
        if (draft.Date.Year < 1970 || draft.Date > today || (source.Previous is not null && draft.Date != source.Previous.IssueDate)
            || (source.Credited is not null && draft.Date < source.Credited.IssueDate))
            errors.Add("date_invalid");
        else if (source.Previous is null)
        {
            var prefix = issuer.Series + "/";
            if (await Bills.AnyAsync(i => i.FiscalNumber != null && i.FiscalNumber.StartsWith(prefix) && i.FiscalDate > draft.Date, ct))
                errors.Add("date_invalid");
        }
        if (source.Customer is null) errors.Add("buyer_incomplete");
        if (source.RequiresReconciliation && !draft.Reconciled) errors.Add("duplicate_check");
        if (bill?.TaxReviewReason is not null && draft.TaxReviewNote.Trim().Length < 10) errors.Add("tax_review");
        if (bill?.OssApplied == true) errors.Add("oss_unsupported");
        if (source.Currency.Length != 3 || !source.Currency.All(char.IsAsciiLetter)) errors.Add("totals_mismatch");
        if (draft.Stamp is not (0m or 2m)) errors.Add("stamp_invalid");

        var buyer = BuyerParty(draft.Recipient, errors);
        var amounts = Calculate(draft, source, issuer, errors);
        var expected = CheckOrigin(source, amounts, issuer, buyer, errors);
        if (source.Credited is { } credit && (source.CreditedSandbox.HasValue && source.CreditedSandbox != setup.Sandbox
            || draft.Recipient != (RecipientOf(credit) with { Code = draft.Recipient.Code, Pec = draft.Recipient.Pec })
            || credit.Issuer.VatId?.Code != issuer.VatNumber
            || (amounts != null && !await CreditAvailableAsync(draft, credit, amounts, ct))))
            errors.Add("credit_invalid");

        if (source.Previous is { } prior && ((bill?.ApprovedSandbox is not null && bill.ApprovedSandbox != setup.Sandbox)
            || prior.Issuer.VatId?.Code != issuer.VatNumber || prior.Number != bill?.FiscalNumber
            || prior.IssueDate != bill?.FiscalDate))
            errors.Add("issuer_incomplete");

        FatturaPaInput? input = null;
        string? preview = null;
        if (errors.Count == 0 && amounts is not null)
        {
            input = Compose(draft, source, issuer, buyer, amounts);
            try
            {
                preview = xml.Build(input);
                if (source.Latest?.Status is PlatformInvoiceSdiStatuses.Rejected or PlatformInvoiceSdiStatuses.Failed
                    && source.Previous is { } previous
                    && (FatturaPaXmlBuilder.Write(previous with { ProgressivoInvio = input.ProgressivoInvio }) == preview
                        || (bill?.SdiError == "00311" && input.RecipientCode == previous.RecipientCode)))
                    errors.Add("unchanged_correction");
            }
            catch (Exception ex) when (ex is DomainException or XmlException or ArgumentException)
            {
                errors.Add("xml_invalid");
            }
        }
        if (!setup.ChannelReady || !issuer.Enabled || (!setup.Sandbox && issuer.Preservation != "external"))
            errors.Add("channel_unavailable");

        var saved = bill is { DraftJson: not null, SdiStatus: PlatformInvoiceSdiStatuses.Review }
            && bill.DraftVersion == draft.Version && bill.DraftJson == JsonSerializer.Serialize(draft);
        var hash = preview is null ? null : Hash(JsonSerializer.Serialize(new
        {
            Draft = draft,
            issuer.Version,
            setup.Sandbox,
            Revision = source.Latest?.Revision,
            Xml = preview,
        }));
        var view = new PlatformDraftView(draft, source.Kind, source.Origin, bill?.TaxReviewReason, source.RequiresReconciliation,
            source.Currency, amounts?.TaxableBase ?? 0, amounts?.VatAmount ?? 0, amounts?.Total ?? 0, expected,
            [.. errors], preview, hash, saved && errors.Count == 0 && hash is not null, setup.Sandbox,
            bill?.FiscalNumber, source.Customer?.Name ?? "");
        return new Prepared(view, input, amounts);
    }

    private static FiscalDocumentAmounts? Calculate(PlatformDraft draft, Source source, PlatformSettings issuer, HashSet<string> errors)
    {
        var lines = new List<FiscalDocumentNetLine>();
        var lineType = source.Kind == "commission" ? FiscalLineType.Commission : FiscalLineType.Other;
        foreach (var line in draft.Lines)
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
        var result = MatchCollectedVat(FiscalDocumentTotals.FromNet(lines, null), source, issuer);
        // Keep the unit price entered by the operator. Recomputing it from a rounded net can lose precision.
        var details = result.Lines.Select((line, n) => line with { UnitPrice = draft.Lines[n].UnitPrice }).ToArray();
        // An existing payment cannot be increased by a stamp. A credit follows the allocation on the invoice being credited.
        var chargeStamp = source.Kind == "manual" || (source.Credited is { } original && original.Total > original.Summary.Sum(x => x.TaxableAmount + x.Tax));
        var stamp = draft.Stamp == 2m ? 2m : 0m;
        if (result.Total + stamp >= 100_000_000_000m) errors.Add("lines_invalid");
        return result with { Lines = details, StampDuty = stamp, Total = result.Total + (chargeStamp ? stamp : 0m) };
    }

    private static FiscalDocumentAmounts MatchCollectedVat(FiscalDocumentAmounts calculated, Source source, PlatformSettings issuer)
    {
        // For a VAT-inclusive amount, rounding the net then adding VAT can lose a cent.
        // Reuse the collected VAT only for an exact match of taxable base and rate.
        if (calculated.Summary is not [{ VatRatePercent: > 0 } row]) return calculated;
        var bill = source.Bill;
        decimal? paidVat = null;
        if ((source.Previous ?? source.Credited)?.Summary is [var prior] && prior.TaxableAmount == row.TaxableAmount
            && prior.VatRatePercent == row.VatRatePercent)
            paidVat = prior.Tax;
        else if (source.Kind == "subscription" && bill is not null && bill.AmountExVat == row.TaxableAmount && bill.VatRatePercent == row.VatRatePercent)
            paidVat = bill.VatAmount;
        else if (source.Kind == "commission" && issuer.CommissionIncludesVat == true && issuer.CommissionVatPercent == row.VatRatePercent
            && bill?.CommissionAmount is { } gross && FiscalDocumentTotals.Net(gross, row.VatRatePercent) == row.TaxableAmount)
            paidVat = gross - row.TaxableAmount;
        if (paidVat is not { } vat || Math.Abs(vat - row.Tax) != 0.01m || vat < 0m) return calculated;

        var lines = calculated.Lines.ToArray();
        var largest = lines.MaxBy(line => line.TotalPrice)!;
        lines[largest.LineNumber - 1] = largest with { VatAmount = largest.VatAmount + vat - row.Tax };
        return calculated with
        {
            Lines = lines,
            Summary = [row with { Tax = vat }],
            VatAmount = vat,
            Total = row.TaxableAmount + vat,
        };
    }

    private static decimal? CheckOrigin(Source source, FiscalDocumentAmounts? amounts, PlatformSettings issuer,
        FatturaPaParty buyer, HashSet<string> errors)
    {
        var bill = source.Bill;
        if (bill is null) return null;
        if (source.Previous is { } previous)
        {
            if (amounts is not null && (previous.Total != amounts.Total || previous.StampDuty != amounts.StampDuty
                || previous.Summary.Sum(s => s.Tax) != amounts.VatAmount))
                errors.Add("totals_mismatch");
            return previous.Total;
        }
        if (source.Kind == "subscription")
        {
            if (string.IsNullOrWhiteSpace(bill.StripeInvoiceId) || (bill.CustomerCountry is { Length: > 0 } country
                && !country.Equals(buyer.Address.CountryCode, StringComparison.OrdinalIgnoreCase))) errors.Add("buyer_incomplete");
            if (amounts is not null && (bill.AmountExVat != amounts.TaxableBase || bill.VatAmount != amounts.VatAmount
                || bill.TotalAmount != amounts.Total || (bill.VatRatePercent is { } rate && amounts.Summary.Any(s => s.VatRatePercent != rate))))
                errors.Add("totals_mismatch");
            return bill.TotalAmount;
        }
        if (source.Kind != "commission") return null;
        if (source.Customer?.OrgType != OrgType.Supplier || buyer.Address.CountryCode != "IT"
            || bill.CommissionAmount is not > 0m || issuer.CommissionIncludesVat is null || issuer.CommissionVatPercent is not > 0m)
        {
            errors.Add("commission_tax_review");
            return null;
        }
        var vatRate = issuer.CommissionVatPercent.Value;
        var amount = bill.CommissionAmount.Value;
        var total = issuer.CommissionIncludesVat.Value ? amount : amount + FiscalDocumentTotals.Vat(amount, vatRate);
        if (amounts is not null && (total != amounts.Total || amounts.Summary.Any(s => s.VatRatePercent != vatRate)))
            errors.Add("totals_mismatch");
        return total;
    }

    private async Task<bool> CreditAvailableAsync(PlatformDraft draft, FatturaPaInput original,
        FiscalDocumentAmounts amounts, CancellationToken ct)
    {
        var otherCredits = await Bills.Where(b => b.CreditForId == draft.CreditForId && b.Id != draft.Id && b.FiscalNumber != null)
            .Select(b => b.Id).ToArrayAsync(ct);
        var revisions = await Attempts.Where(a => otherCredits.Contains(a.InvoiceId))
            .Select(a => new { a.InvoiceId, a.Revision, a.InputJson }).ToListAsync(ct);
        var used = revisions.GroupBy(a => a.InvoiceId).Select(g =>
            JsonSerializer.Deserialize<FatturaPaInput>(g.MaxBy(r => r.Revision)!.InputJson)!).ToList();
        if (used.Count != otherCredits.Length || used.Sum(x => x.Total) + amounts.Total > original.Total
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
    private static string? Text(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static FatturaPaParty BuyerParty(PlatformRecipient buyer, HashSet<string> errors)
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

    private static FatturaPaInput Compose(PlatformDraft draft, Source source, PlatformSettings issuer,
        FatturaPaParty buyer, FiscalDocumentAmounts amounts)
    {
        var vat = new FatturaPaId("IT", issuer.VatNumber);
        var seller = new FatturaPaParty(vat, Text(issuer.FiscalCode), issuer.LegalName, null, null,
            new(issuer.Street, Text(issuer.Civic), issuer.Postal, issuer.City, issuer.Province, "IT"), issuer.Regime);
        var destination = FatturaPaXmlBuilder.DestinationCode(buyer.Address.CountryCode, draft.Recipient.Code);
        var credit = source.Credited;
        return new FatturaPaInput(vat, "BOZZA", seller, buyer, destination,
            destination == FatturaPaXmlBuilder.NoChannelCode ? Text(draft.Recipient.Pec) : null,
            credit is null ? "TD01" : "TD04", source.Previous?.Number ?? "BOZZA", draft.Date, source.Currency,
            amounts.Lines, amounts.Summary, amounts.StampDuty, amounts.Total,
            credit is null ? null : new FatturaPaRelatedDocument(credit.Number, credit.IssueDate));
    }
}

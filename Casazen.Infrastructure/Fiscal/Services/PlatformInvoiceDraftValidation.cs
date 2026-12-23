using System.Text.Json;
using System.Xml;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Fiscal;
using Casazen.Core.Services;
using Microsoft.EntityFrameworkCore;
using static Casazen.Infrastructure.Services.InvoiceDraftRules;

namespace Casazen.Infrastructure.Services;

public sealed partial class PlatformInvoiceDraftService
{
    private sealed record Prepared(PlatformDraftView View, FatturaPaInput? Input, FiscalDocumentAmounts? Amounts);

    private static void EnsureShape(PlatformDraft draft)
    {
        if (draft.TaxReviewNote is null or { Length: > 1000 }
            || !InvoiceDraftRules.ValidShape(draft.Id, draft.Recipient, draft.Lines)) throw Invalid();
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
        if (!setup.ChannelReady || !issuer.Enabled || (!setup.Sandbox && !setup.PreservationReady))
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
        var lineType = source.Kind == "commission" ? FiscalLineType.Commission : FiscalLineType.Other;
        var parsed = InvoiceDraftRules.Calculate(draft.Lines, lineType, null, errors);
        if (parsed is null) return null;
        var result = MatchCollectedVat(parsed, source, issuer);
        // An existing payment cannot be increased by a stamp. A credit follows the allocation on the invoice being credited.
        var chargeStamp = source.Kind == "manual" || (source.Credited is { } original && original.Total > original.Summary.Sum(x => x.TaxableAmount + x.Tax));
        var stamp = draft.Stamp == 2m ? 2m : 0m;
        if (result.Total + stamp >= 100_000_000_000m) errors.Add("lines_invalid");
        return result with { StampDuty = stamp, Total = result.Total + (chargeStamp ? stamp : 0m) };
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
        var guarantee = PlatformCommissionKeys.IsGuarantee(bill.CommissionKey);
        if (source.Customer is null || (!guarantee && source.Customer.OrgType != OrgType.Supplier)
            || (guarantee && issuer.CommissionIncludesVat != true) || buyer.Address.CountryCode != "IT"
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
        return used.Count == otherCredits.Length && InvoiceDraftRules.CreditFits(original, amounts, used);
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

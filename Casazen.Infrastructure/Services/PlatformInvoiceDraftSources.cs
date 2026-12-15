using System.Text.Json;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using static Casazen.Core.Services.PlatformInvoiceSdiStatuses;

namespace Casazen.Infrastructure.Services;

public sealed partial class PlatformInvoiceDraftService
{
    private sealed record Source(
        PlatformInvoice? Bill, Org? Customer, string Kind, string Currency, string? Origin,
        PlatformInvoiceAttempt? Latest, FatturaPaInput? Previous, FatturaPaInput? Credited, Guid? CreditForId, bool? CreditedSandbox)
    {
        public bool RequiresReconciliation => (Kind == "subscription" && Bill?.RecipientSnapshot is null)
            || Latest?.Status == Ready;
    }

    private async Task<Source> SourceAsync(Guid? id, Guid? orgId, Guid? creditForId, Guid? version, CancellationToken ct)
    {
        PlatformInvoice? bill = null;
        PlatformInvoiceAttempt? latest = null;
        FatturaPaInput? credited = null;
        bool? creditedSandbox = null;
        if (id.HasValue)
        {
            if (db.PlatformInvoices.Local.FindEntry(id.Value) is { } tracked)
                tracked.State = EntityState.Detached;
            bill = await Bills.Include(i => i.Org).SingleOrDefaultAsync(i => i.Id == id, ct);
            if (bill is null && version != Guid.Empty) throw new KeyNotFoundException();
        }
        if (bill is not null)
        {
            if (version.HasValue && (bill.DraftVersion != version || bill.OrgId != orgId || bill.CreditForId != creditForId))
                throw Conflict();
            orgId = bill.OrgId;
            creditForId = bill.CreditForId;
            latest = await Attempts.Where(a => a.InvoiceId == bill.Id).OrderByDescending(a => a.Revision).FirstOrDefaultAsync(ct);
            EnsureEditable(bill, latest);
        }

        if (creditForId is { } originalId)
        {
            var original = await Bills.AsNoTracking().SingleOrDefaultAsync(i => i.Id == originalId, ct)
                ?? throw new KeyNotFoundException();
            if (original.CreditForId.HasValue || original.SdiStatus != Delivered || original.FiscalNumber is null
                || original.SdiTransmissionId is null || (orgId.HasValue && orgId != original.OrgId))
                throw Conflict("credit_invalid");
            orgId = original.OrgId;
            creditedSandbox = original.ApprovedSandbox;
            var input = await Attempts.Where(a => a.InvoiceId == originalId && a.OrgId == original.OrgId
                && a.Status == Delivered && a.TransmissionId == original.SdiTransmissionId)
                .Select(a => a.InputJson).SingleOrDefaultAsync(ct);
            if (input is null || JsonSerializer.Deserialize<FatturaPaInput>(input) is not { DocumentTypeCode: "TD01" } invoice
                || invoice.Number != original.FiscalNumber || invoice.Total != original.TotalAmount)
                throw Conflict("credit_invalid");
            credited = invoice;
        }

        var customer = orgId is null || orgId == Guid.Empty ? null
            : bill?.Org ?? await db.Orgs.AsNoTracking().SingleOrDefaultAsync(x => x.Id == orgId, ct) ?? throw new KeyNotFoundException();
        var kind = credited is not null ? "credit" : bill is null ? "manual" : bill.AutomationKind ?? "subscription";
        if (kind is not ("subscription" or "commission" or "manual" or "credit") || (kind == "credit" && credited is null))
            throw Conflict();
        var currency = credited?.Currency ?? bill?.Currency?.ToUpperInvariant() ?? (kind == "manual" ? "EUR" : "");
        var origin = credited?.Number ?? bill?.CommissionKey ?? bill?.StripeInvoiceNumber ?? bill?.StripeInvoiceId;
        return new Source(bill, customer, kind, currency, origin, latest,
            latest is null ? null : JsonSerializer.Deserialize<FatturaPaInput>(latest.InputJson) ?? throw Conflict(),
            credited, creditForId, creditedSandbox);
    }

    private static void EnsureEditable(PlatformInvoice bill, PlatformInvoiceAttempt? latest)
    {
        if (bill is { SdiError: "openapi_invalid_xml", SdiTransmissionId: null, FiscalNumber: not null, FiscalDate: not null }
            && latest is { Status: Failed, ErrorCode: "openapi_invalid_xml", TransmissionId: null, SubmittedAt: null }
            && latest.OrgId == bill.OrgId
            && ((bill.SdiStatus == Failed && bill.DispatchState == "failed")
                || (bill.SdiStatus == PlatformInvoiceSdiStatuses.Review && bill.DispatchState is null)))
            return;
        if (bill.DispatchState is not (null or "rejected")) throw Conflict();
        if (latest is null)
        {
            if (bill.SdiStatus is not (ManualRequired or Pending or Failed or Queued or PlatformInvoiceSdiStatuses.Review)
                || (bill.SdiStatus == Failed && bill.AutomationKind is not null)
                || bill.SdiTransmissionId is not null || bill.FiscalNumber is not null || bill.ApprovedAt is not null)
                throw Conflict();
            return;
        }
        if (bill.FiscalNumber is null || bill.FiscalDate is null || latest.OrgId != bill.OrgId) throw Conflict();
        if (latest.Status == Rejected && bill.SdiStatus is Rejected or PlatformInvoiceSdiStatuses.Review) return;
        // A pre-approval XML with a recorded missing provider was never submitted. A timeout is not equivalent.
        if (latest.Status == Ready && bill.SdiStatus is Ready or PlatformInvoiceSdiStatuses.Review
            && bill.SdiError == "provider_unconfigured" && bill.SdiTransmissionId is null
            && latest.TransmissionId is null && latest.SubmittedAt is null && bill.ApprovedAt is null) return;
        throw Conflict();
    }

    private async Task<PlatformDraft> PrefillAsync(Source source, PlatformSettings issuer, CancellationToken ct)
    {
        var existing = source.Previous ?? source.Credited;
        var buyer = existing is null ? await BuyerAsync(source, ct) : RecipientOf(existing);
        var lines = existing?.Lines.Select(line => new PlatformDraftLine(line.Description, line.Quantity, line.UnitPrice,
            line.VatRatePercent, line.NatureCode ?? "")).ToArray() ?? [InitialLine(source, issuer)];
        return new PlatformDraft(source.Bill?.Id ?? Guid.NewGuid(), Guid.Empty, source.Customer?.Id ?? Guid.Empty,
            source.CreditForId,
            source.Previous?.IssueDate ?? Today, buyer, lines, existing?.StampDuty ?? 0m, "", false);
    }

    private PlatformDraftLine InitialLine(Source source, PlatformSettings issuer)
    {
        var bill = source.Bill;
        if (bill is null) return new("", 1m, 0m, 0m, "");
        if (source.Kind == "commission")
        {
            var rate = issuer.CommissionVatPercent ?? 0m;
            var net = bill.CommissionAmount ?? 0m;
            if (issuer.CommissionIncludesVat == true && rate is > 0 and <= 100) net = FiscalDocumentTotals.Net(net, rate);
            var month = bill.CommissionKey is { Length: >= 7 } key ? key[..7] : "";
            return new($"Commissioni CasaZen {month}".TrimEnd(), 1m, net, rate, "");
        }
        var nature = bill.VatRatePercent is null or 0 ? config[$"PlatformBilling:VatNature:{bill.VatTreatment}"] : "";
        return new($"Abbonamento CasaZen {source.Origin}".TrimEnd(), 1m, bill.AmountExVat, bill.VatRatePercent ?? 0m, nature ?? "");
    }

    private async Task<PlatformRecipient> BuyerAsync(Source source, CancellationToken ct)
    {
        var bill = source.Bill;
        var org = source.Customer;
        if (org is null) return new("", "", "", "", "", "", "", "", "IT", "", "");
        var buyer = bill?.RecipientSnapshot is null ? null : JsonSerializer.Deserialize<PlatformBuyer>(bill.RecipientSnapshot);
        if (buyer is null && history is not null && bill?.StripeInvoiceId is not null)
            buyer = await history.GetAsync(bill, ct);
        var profile = await db.OrgFiscalIssuerProfiles.IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
            .AsNoTracking().OfOrganization(org.Id).SingleOrDefaultAsync(ct);
        var supplier = org.OrgType != OrgType.Supplier ? null
            : await db.SupplierProfiles.IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
                .AsNoTracking().FirstOrDefaultAsync(s => s.OrgId == org.Id, ct);
        return new PlatformRecipient(
            buyer?.Name ?? supplier?.LegalName ?? profile?.LegalName ?? org.LegalName ?? "",
            buyer?.Vat ?? supplier?.VatNumber ?? profile?.VatNumber ?? org.VatId ?? org.PartitaIvaNumber ?? "",
            buyer?.FiscalCode ?? org.BillingFiscalCode ?? profile?.FiscalCode ?? "",
            buyer?.Street ?? profile?.AddressStreet ?? "", buyer?.Civic ?? profile?.AddressCivic ?? "",
            buyer?.Postal ?? profile?.PostalCode ?? "", buyer?.City ?? profile?.City ?? "",
            buyer?.Province ?? profile?.Province ?? "",
            buyer?.Country ?? bill?.CustomerCountry ?? org.BillingCountry ?? profile?.CountryCode ?? "",
            buyer?.Code ?? org.BillingSdiRecipientCode ?? "", buyer?.Pec ?? org.BillingPecEmail ?? "");
    }

    private static PlatformRecipient RecipientOf(FatturaPaInput input)
    {
        var buyer = input.Recipient;
        var address = buyer.Address;
        return new PlatformRecipient(buyer.Denomination ?? "",
            buyer.VatId is { } id && id.Code != FatturaPaParties.ForeignPrivateCode ? id.CountryCode + id.Code : "",
            buyer.FiscalCode ?? "", address.Street, address.Civic ?? "", address.PostalCode, address.City, address.Province ?? "",
            address.CountryCode, input.RecipientCode ?? "", input.RecipientPec ?? "");
    }
}

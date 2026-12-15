using System.Security.Cryptography;
using System.Text.Json;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Services;
using Casazen.Core.Suppliers;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.External.Sdi;
using Casazen.Infrastructure.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Web.BackgroundJobs;

/// <summary>SDI is a separate obligation from collecting a payment or issuing a Stripe invoice.</summary>
public sealed class SellerElectronicInvoices(AppDbContext db, IFiscalDelegationService delegation,
    IFiscalTaxRuleResolver taxRules, IFatturaPaXmlBuilder xml, ISdiEInvoiceProvider channel,
    IDataProtectionProvider protection, IWorkspaceSdiAccess access, TimeProvider clock)
{
    public async Task<bool> IsActiveAsync(Guid orgId, CancellationToken ct) =>
        await Profile(orgId, ct) is { } profile && await access.IsIssuerActiveAsync(orgId, profile.Id, ct);

    public async Task EnqueueAsync(ServiceRequestPayment p, ServiceBilling state, SellerDocument doc, CancellationToken ct)
    {
        if (state.Documents.Any(d => d.Id == doc.Id)) return;
        var grant = await delegation.GetAsync(p.SupplierOrgId, ct);
        // No subsequent subscription may opt an old invoice into automatic processing.
        if (grant.CanSubmit && grant.GrantedAt <= doc.IssuedAt && await IsActiveAsync(p.SupplierOrgId, ct) &&
            (doc.Kind == "invoice" || state.Documents.Any(d => d.Kind == "invoice" && d.GrantedAt == grant.GrantedAt)))
        {
            doc.GrantedAt = grant.GrantedAt;
            doc.Status = "pending";
        }
        state.Documents.Add(doc);
    }

    private IDataProtector Protector(ServiceRequestPayment p, SellerDocument d) =>
        protection.CreateProtector("SellerSdi.v1", p.SupplierOrgId.ToString("N"), p.Id.ToString("N"), d.Id.ToString("N"));

    public SdiDocumentSubmission Stored(ServiceRequestPayment p, SellerDocument d) =>
        JsonSerializer.Deserialize<SdiDocumentSubmission>(Protector(p, d).Unprotect(d.ProtectedSubmission!))!;

    public async Task AdvanceAsync(ServiceRequestPayment p, ServiceBilling state, SellerDocument d, Func<Task> save, CancellationToken ct)
    {
        if (d.Status is "manual" or "preserved" or "rejected" or "blocked") return;
        if (p.ServiceRequest.SupplierOrgId != p.SupplierOrgId || d.GrantedAt == null)
            throw new InvalidOperationException("Inconsistent seller");
        var grant = await delegation.GetAsync(p.SupplierOrgId, ct);
        // Outstanding outcomes remain readable after downgrade. A legacy deposit still needs its original mandate.
        var mandate = grant.Delegated && grant.GrantedAt == d.GrantedAt;
        var authorized = mandate && grant.CanSubmit && await IsActiveAsync(p.SupplierOrgId, ct);
        if (!authorized && d.Status != "submitted" && !(mandate && d.Status == "delivered"))
        {
            d.ErrorCode = "authorization_expired";
            if (d.TransmissionId == null && d.ProtectedSubmission is null) d.Status = "manual";
            return;
        }
        if (d.Kind == "credit" && !state.Documents.Any(x => x.Kind == "invoice" && x.Status is "delivered" or "preserved"))
        {
            d.ErrorCode = "awaiting_invoice";
            return;
        }
        try
        {
            d.ErrorCode = null;
            if (d.Status == "pending")
            {
                if (!await channel.WorkspaceReadyAsync(p.SupplierOrgId, ct)) { d.ErrorCode = "sdi_unavailable"; return; }
                if (d.ProtectedSubmission == null)
                {
                    var submission = await BuildAsync(p, state, d, ct);
                    d.ProtectedSubmission = Protector(p, d).Protect(JsonSerializer.Serialize(submission));
                    await save();
                }
                var answer = await channel.SubmitDocumentAsync(Stored(p, d), ct);
                if (!answer.Accepted || string.IsNullOrWhiteSpace(answer.TransmissionId))
                {
                    d.ErrorCode = answer.Detail == "quota_exhausted" ? "sdi_quota_exhausted" : answer.Error ?? "sdi_unavailable";
                    if (answer.Error == SdiSubmissionErrors.ProviderRefused && answer.Detail is null or "openapi_invalid_xml")
                        d.Status = "blocked";
                    return;
                }
                d.TransmissionId = answer.TransmissionId;
                d.Status = "submitted";
                await save();
                return;
            }
            if (d.Status == "submitted")
            {
                if (!channel.CanPollWorkspace()) { d.ErrorCode = "sdi_unavailable"; return; }
                var result = await channel.GetStatusAsync(d.TransmissionId!, ct);
                if (result.Status == SdiOutcomeKind.Rejected)
                {
                    d.Status = "rejected";
                    d.ErrorCode = result.ErrorCode ?? "sdi_rejected";
                    d.Rejections.Add(new(d.TransmissionId!, d.ErrorCode, clock.GetUtcNow().UtcDateTime));
                    return;
                }
                if (result.Status != SdiOutcomeKind.Delivered) return;
                if (!string.IsNullOrWhiteSpace(result.PreservationReceipt))
                {
                    d.PreservationReceipt = result.PreservationReceipt;
                    d.Status = "preserved";
                    return;
                }
                d.Status = "delivered";
                await save();
            }
            if (d.Status == "delivered" && mandate && NeedsPreservation(d))
            {
                var receipt = await channel.PreserveAsync(Stored(p, d), d.TransmissionId!, ct);
                if (string.IsNullOrWhiteSpace(receipt)) { d.ErrorCode = "preservation_pending"; return; }
                d.PreservationReceipt = receipt;
                d.Status = "preserved";
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or SdiProviderException or CryptographicException ||
                                    ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            d.ErrorCode = "channel_unavailable";
        }
        catch (Exception ex) when (ex is DomainException or InvalidOperationException or ArgumentException)
        {
            d.ErrorCode = ex is DomainException domain ? domain.Code : "verify_fiscal_data";
            if (d.Status == "pending" && d.ProtectedSubmission == null) d.Status = "blocked";
        }
    }

    // Workspace Openapi uses external preservation.
    public static bool NeedsPreservation(SellerDocument d) =>
        d.TransmissionId?.StartsWith("openapi:", StringComparison.Ordinal) != true;

    public async Task<SdiDocumentSubmission> BuildAsync(ServiceRequestPayment p, ServiceBilling state, SellerDocument d, CancellationToken ct, bool manualExport = false)
    {
        if (p.SupplierOrgId != p.ServiceRequest.SupplierOrgId || p.SupplierOrg.Id != p.SupplierOrgId)
            throw new InvalidOperationException();
        var profile = await Profile(p.SupplierOrgId, ct) ?? throw new InvalidOperationException();
        var vat = Required(p.SupplierOrg.PartitaIvaNumber);
        var name = Required(profile.LegalName);
        if (profile.CountryCode != "IT" || profile.DocumentRegime is not (DocumentRegime.VatOrdinary or DocumentRegime.VatFlatRate))
            throw new InvalidOperationException();
        var date = RomeCalendar.DateInRome(d.IssuedAt);
        var rule = taxRules.Resolve("IT", profile.DocumentRegime, profile.StayVatTreatment, profile.CleaningFeeTreatment, date);
        var seller = new FatturaPaParty(new("IT", vat), p.SupplierOrg.FiscalCode, name, null, null,
            Address(profile), Required(rule.FatturaPaRegimeCode));
        var rate = rule.RateOf(FiscalLineType.ExtraService);
        var amounts = FiscalDocumentTotals.FromGross([new FiscalDocumentGrossLine(
            p.ServiceRequest.ServiceNameSnapshot ?? p.ServiceRequest.Category, 1, d.AmountCents / 100m,
            rate.Percent, rate.NatureCode, FiscalLineType.ExtraService)], rule.StampDuty);
        if (amounts.Total * 100 != d.AmountCents || amounts.VatAmount * 100 != d.VatCents ||
            (amounts.StampDuty > 0 && !profile.VirtualStampConfirmed))
            throw new DomainRuleException("verify_vat_or_stamp", "FiscalDocumentAmountsInvalid");

        FatturaPaParty buyer;
        string? code = null, pec = null;
        if (p.PayerKind == ServicePayerKind.Host && p.PayerOrg is { } org && org.Id == p.PayerOrgId &&
            org.Id == p.ServiceRequest.OrgId && org.Id != p.SupplierOrgId)
        {
            var host = await Profile(org.Id, ct) ?? throw new InvalidOperationException();
            var taxId = org.PartitaIvaNumber ?? org.VatId;
            var cf = org.FiscalCode ?? org.BillingFiscalCode;
            if (string.IsNullOrWhiteSpace(taxId) && string.IsNullOrWhiteSpace(cf)) throw new InvalidOperationException();
            if (taxId?.StartsWith(host.CountryCode, StringComparison.OrdinalIgnoreCase) == true) taxId = taxId[2..];
            buyer = new(string.IsNullOrWhiteSpace(taxId) ? null : new(host.CountryCode, taxId), cf,
                Required(host.LegalName ?? org.LegalName ?? org.Name), null, null, Address(host));
            code = host.IssuerSdiRecipientCode ?? org.BillingSdiRecipientCode;
            pec = host.IssuerPec ?? org.BillingPecEmail;
        }
        else if (p.PayerKind == ServicePayerKind.Private && p.PayerOrgId == null &&
            p.ServiceRequest.RentalContext == ServiceRequestRentalContext.Showcase && p.ServiceRequest.CustomerBilling is { } person)
        {
            var foreign = person.CountryCode != "IT";
            buyer = new(foreign ? new(person.CountryCode, FatturaPaParties.ForeignPrivateCode) : null,
                foreign ? null : Required(person.FiscalCode), Required(person.FullName), null, null,
                new(person.Address, null, person.PostalCode, person.City, person.Province, person.CountryCode));
        }
        else throw new InvalidOperationException();

        var automatic = !manualExport && d.Status != "manual";
        var fileId = manualExport && d.Status is "blocked" or "rejected" ? d.Id : d.AttemptId;
        var third = automatic ? await access.ThirdPartyAsync(ct)
            ?? throw new InvalidOperationException() : null;
        var transmitter = third?.VatId ?? seller.VatId!;
        var credit = d.Kind == "credit";
        var related = credit ? state.Documents.Single(x => x.Kind == "invoice") : null;
        var input = new FatturaPaInput(transmitter, SdiFileNames.Progressive(fileId), seller, buyer, code, pec,
            credit ? rule.CreditNoteTypeCode : rule.InvoiceTypeCode, Required(d.Number), date, p.Currency.ToUpperInvariant(),
            amounts.Lines, amounts.Summary, amounts.StampDuty, amounts.Total,
            related == null ? null : new(Required(related.Number), RomeCalendar.DateInRome(related.IssuedAt)))
        {
            IssuedBy = automatic ? FatturaPaIssuedBy.ThirdParty : FatturaPaIssuedBy.Issuer,
            ThirdPartyIssuer = third,
        };
        return new(p.SupplierOrgId, fileId, profile.Id, vat, name,
            SdiFileNames.Of("IT", transmitter.Code, fileId), xml.Build(input));
    }

    private Task<OrgFiscalIssuerProfile?> Profile(Guid id, CancellationToken ct) =>
        db.OrgFiscalIssuerProfiles.AsNoTracking().IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
            .OfOrganization(id).SingleOrDefaultAsync(ct);

    private static FatturaPaAddress Address(OrgFiscalIssuerProfile p) =>
        new(Required(p.AddressStreet), p.AddressCivic, Required(p.PostalCode), Required(p.City), p.Province, p.CountryCode);

    private static string Required(string? value) =>
        string.IsNullOrWhiteSpace(value) ? throw new InvalidOperationException() : value.Trim();
}

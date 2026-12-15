using System.Security.Cryptography;
using System.Text.Json;
using System.Xml;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Services;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Casazen.Infrastructure.Services;

public sealed record SupplierInvoiceDraft(Guid Id, DateOnly Date, PlatformRecipient Recipient, PlatformDraftLine[] Lines, Guid? CreditForId);
public sealed record SupplierInvoiceIssue(SupplierInvoiceDraft Draft, string PreviewHash, bool Confirm);
public sealed record SupplierInvoicePreview(string Xml, string PreviewHash, decimal Net, decimal Vat, decimal Stamp, decimal Total, bool Sandbox);

/// <summary>Supplier-issued documents outside a CasaZen service payment. The supplier is resolved from the signed-in user.</summary>
public sealed partial class SupplierFreeInvoiceService(AppDbContext db, IFiscalDelegationService delegation,
    IWorkspaceSdiAccess access, IFiscalTaxRuleResolver taxRules, IFatturaPaXmlBuilder xml,
    ISdiEInvoiceProvider channel, IDataProtectionProvider protection, TimeProvider clock)
{
    private sealed record Revision(SupplierInvoiceDraft Draft, FatturaPaInput Input, Guid ProfileId, Guid AttemptId,
        string Xml, DateTime GrantedAt, bool Sandbox, string Actor, DateTime ApprovedAt,
        string? TransmissionId = null, string? ErrorCode = null, string? PreservationReceipt = null);
    private sealed record Prepared(SupplierInvoicePreview View, SupplierFreeInvoice? Document,
        FatturaPaInput Input, Guid ProfileId, DateTime GrantedAt);

    private DateTime Now => clock.GetUtcNow().UtcDateTime;
    private static DomainConflictException Conflict(string code = "invoice_conflict") => new(code, "PlatformDraftInvalid");
    private static DomainRuleException Invalid(string code) => new(code, "PlatformDraftInvalid");
    private static DomainForbiddenException Forbidden() => new("fiscal_addon_required", "FiscalAddonRequired");
    private IQueryable<SupplierFreeInvoice> Documents(Guid orgId) => db.SupplierFreeInvoices
        .IgnoreQueryFilters([AppDbContext.TenantQueryFilter]).Where(x => x.OrgId == orgId);

    private IDataProtector Protector(SupplierFreeInvoice document) => protection.CreateProtector(
        "SupplierInvoice.v1", document.OrgId.ToString("N"), document.Id.ToString("N"));
    private List<Revision> History(SupplierFreeInvoice document) =>
        JsonSerializer.Deserialize<List<Revision>>(Protector(document).Unprotect(document.ProtectedData))!;
    private void Store(SupplierFreeInvoice document, List<Revision> history)
    {
        document.Version = Guid.NewGuid();
        document.ProtectedData = Protector(document).Protect(JsonSerializer.Serialize(history));
    }

    private static SdiDocumentSubmission Submission(Guid orgId, Revision revision) =>
        new(orgId, revision.AttemptId, revision.ProfileId, revision.Input.Issuer.VatId!.Code,
            revision.Input.Issuer.Denomination!, SdiFileNames.Of("IT", revision.Input.Transmitter.Code, revision.AttemptId), revision.Xml);

    public async Task<SdiDocumentSubmission?> DownloadAsync(Guid orgId, Guid id, CancellationToken ct)
    {
        var document = await Documents(orgId).AsNoTracking().SingleOrDefaultAsync(d => d.Id == id, ct);
        return document == null ? null : Submission(orgId, History(document)[^1]);
    }

    public async Task<SupplierInvoiceDraft?> DraftAsync(Guid orgId, Guid id, CancellationToken ct)
    {
        var document = await Documents(orgId).AsNoTracking().SingleOrDefaultAsync(d => d.Id == id, ct);
        if (document == null) return null;
        var revision = History(document)[^1];
        if (!(await delegation.GetAsync(orgId, ct)).CanSubmit || !await access.IsIssuerActiveAsync(orgId, revision.ProfileId, ct))
            throw Forbidden();
        return revision.Draft;
    }

    public async Task<(object[] Rows, bool HasNext)> ListAsync(Guid orgId, int page, CancellationToken ct)
    {
        var documents = await Documents(orgId).AsNoTracking().OrderByDescending(x => x.CreatedAt).ThenBy(x => x.Id)
            .Skip((page - 1) * 100).Take(101).ToListAsync(ct);
        var rows = documents.Take(100).Select(d =>
        {
            var revision = History(d)[^1];
            return new
            {
                d.Id,
                d.Number,
                Kind = d.CreditForId.HasValue ? "credit" : "invoice",
                AmountCents = decimal.ToInt64(revision.Input.Total * 100m),
                d.Status,
                revision.ErrorCode,
                revision.PreservationReceipt,
                IssuedAt = d.IssueDate,
                RequestId = (Guid?)null,
                CanCorrectCustomer = false,
                CanCorrect = d.Status is "rejected" or "blocked",
                CanDownloadXml = true,
                d.CreditForId,
                revision.Sandbox,
                Customer = revision.Draft.Recipient.Name,
            };
        }).ToArray();
        return (rows, documents.Count > 100);
    }

    public async Task<SupplierInvoicePreview> PreviewAsync(Guid orgId, SupplierInvoiceDraft draft, CancellationToken ct) =>
        (await PrepareAsync(orgId, draft, ct)).View;

    public async Task IssueAsync(Guid orgId, SupplierInvoiceIssue issue, string actor, CancellationToken ct)
    {
        if (!issue.Confirm || issue.Draft is null || string.IsNullOrWhiteSpace(actor)) throw Invalid("confirmation_required");
        var draft = issue.Draft;
        // The supplier profile lock also serializes number allocation and concurrent partial credit notes.
        await using var tx = await PostgresAdvisoryLocks.BeginLockedTransactionAsync(
            db, ct, (PostgresAdvisoryLocks.Scope.OrgFiscalRegime, orgId.ToString("N")));
        var prepared = await PrepareAsync(orgId, draft, ct);
        if (issue.PreviewHash != prepared.View.PreviewHash) throw Conflict("preview_expired");
        var document = prepared.Document;
        List<Revision> history;
        if (document == null)
        {
            var sequence = (await Documents(orgId).MaxAsync(x => (int?)x.Sequence, ct) ?? 0) + 1;
            document = new SupplierFreeInvoice
            {
                Id = draft.Id,
                OrgId = orgId,
                CreditForId = draft.CreditForId,
                Sequence = sequence,
                Number = FormattableString.Invariant($"CZL/{draft.Date.Year}/{sequence:D6}"),
                IssueDate = draft.Date,
                CreatedAt = Now,
                CreatedBy = actor,
                Status = "pending",
                ProtectedData = "",
            };
            db.SupplierFreeInvoices.Add(document);
            history = [];
        }
        else history = History(document);

        var attemptId = Guid.NewGuid();
        var input = prepared.Input with { Number = document.Number, ProgressivoInvio = SdiFileNames.Progressive(attemptId) };
        history.Add(new(draft, input, prepared.ProfileId, attemptId, xml.Build(input), prepared.GrantedAt, access.Sandbox, actor, Now));
        document.Status = "pending";
        document.NextAttemptAt = Now;
        Store(document, history);
        try
        {
            await db.SaveChangesAsync(ct);
            if (tx is not null) await tx.CommitAsync(ct);
        }
        catch (DbUpdateConcurrencyException) { throw Conflict(); }
        catch (DbUpdateException e) when (e.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            throw Conflict();
        }
    }

    private async Task<Prepared> PrepareAsync(Guid orgId, SupplierInvoiceDraft draft, CancellationToken ct)
    {
        if (!InvoiceDraftRules.ValidShape(draft.Id, draft.Recipient, draft.Lines)) throw Invalid("invoice_draft_invalid");
        var grant = await delegation.GetAsync(orgId, ct);
        if (!grant.CanSubmit) throw Forbidden();
        var profile = await db.OrgFiscalIssuerProfiles.AsNoTracking().IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
            .OfOrganization(orgId).SingleOrDefaultAsync(ct);
        if (profile == null || !await access.IsIssuerActiveAsync(orgId, profile.Id, ct)) throw Forbidden();
        var org = await db.Orgs.AsNoTracking().SingleOrDefaultAsync(o => o.Id == orgId && o.OrgType == OrgType.Supplier, ct);
        if (org?.PartitaIvaNumber is not { Length: > 0 } vat || profile.CountryCode != "IT"
            || profile.DocumentRegime is not (DocumentRegime.VatOrdinary or DocumentRegime.VatFlatRate)
            || profile.LegalName is null || profile.AddressStreet is null || profile.PostalCode is null || profile.City is null)
            throw new DomainRuleException(DocumentIssuerErrorCodes.ProfileIncomplete,
                DocumentIssuerErrorCodes.MessageKeyOf(DocumentIssuerErrorCodes.ProfileIncomplete));
        if (await access.ThirdPartyAsync(ct) is not { VatId: { } transmitter } third || !await channel.WorkspaceReadyAsync(orgId, ct))
            throw new DomainConflictException("sdi_unavailable", "PlatformInvoiceSdiUnavailable");
        if (!await access.HasQuotaAsync(orgId, profile.Id, ct))
            throw new DomainConflictException("sdi_quota_exhausted", "SdiQuotaExhausted");

        var existing = await Documents(orgId).SingleOrDefaultAsync(x => x.Id == draft.Id, ct);
        if (existing != null && (existing.Status is not ("blocked" or "rejected")
            || existing.CreditForId != draft.CreditForId || existing.IssueDate != draft.Date)) throw Conflict();
        if (draft.Date.Year < 1970 || draft.Date > clock.TodayInRomeAsDateOnly()
            || (existing == null && await Documents(orgId).AnyAsync(i => i.IssueDate > draft.Date, ct)))
            throw Invalid("date_invalid");

        var rule = taxRules.Resolve("IT", profile.DocumentRegime, profile.StayVatTreatment, profile.CleaningFeeTreatment, draft.Date);
        var seller = new FatturaPaParty(new("IT", vat), org.FiscalCode, profile.LegalName, null, null,
            new(profile.AddressStreet, profile.AddressCivic, profile.PostalCode, profile.City, profile.Province, "IT"), rule.FatturaPaRegimeCode);
        var errors = new HashSet<string>();
        var buyer = InvoiceDraftRules.BuyerParty(draft.Recipient, errors);
        var amounts = InvoiceDraftRules.Calculate(draft.Lines, FiscalLineType.ExtraService, rule.StampDuty, errors);
        if (errors.Count != 0 || amounts == null || amounts.Total >= 100_000_000_000m)
            throw Invalid(errors.FirstOrDefault() ?? "lines_invalid");
        if (profile.DocumentRegime == DocumentRegime.VatFlatRate
            && amounts.Summary.Any(s => s.VatRatePercent != 0 || s.NatureCode != "N2.2")) throw Invalid("vat_nature");
        if (amounts.StampDuty > 0 && !profile.VirtualStampConfirmed) throw Invalid("verify_vat_or_stamp");
        var previous = existing == null ? null : History(existing)[^1];
        if (previous != null && (previous.Input.Issuer.VatId != seller.VatId || previous.Sandbox != access.Sandbox
            || previous.Input.Total != amounts.Total)) throw Conflict();
        var related = await RelatedAsync(orgId, draft, seller, buyer, amounts, ct);
        var code = FatturaPaXmlBuilder.DestinationCode(buyer.Address.CountryCode, draft.Recipient.Code);
        var input = new FatturaPaInput(transmitter, "BOZZA", seller, buyer, code,
            code == FatturaPaXmlBuilder.NoChannelCode ? InvoiceDraftRules.Text(draft.Recipient.Pec) : null,
            related is null ? "TD01" : "TD04", existing?.Number ?? "BOZZA", draft.Date, "EUR",
            amounts.Lines, amounts.Summary, amounts.StampDuty, amounts.Total, related)
        {
            IssuedBy = FatturaPaIssuedBy.ThirdParty,
            ThirdPartyIssuer = third,
        };
        string preview;
        try { preview = xml.Build(input); }
        catch (Exception ex) when (ex is XmlException or ArgumentException) { throw Invalid("verify_fiscal_data"); }
        if (previous != null && (FatturaPaXmlBuilder.Write(previous.Input with { ProgressivoInvio = input.ProgressivoInvio }) == preview
            || (previous.ErrorCode == "00311" && input.RecipientCode == previous.Input.RecipientCode)))
            throw Invalid("unchanged_correction");
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new
        {
            orgId,
            draft,
            profile.Id,
            grant.GrantedAt,
            Version = existing?.Version,
            access.Sandbox,
            preview,
        });
        var hash = Convert.ToHexString(SHA256.HashData(bytes));
        var view = new SupplierInvoicePreview(preview, hash, amounts.TaxableBase, amounts.VatAmount,
            amounts.StampDuty, amounts.Total, access.Sandbox);
        return new(view, existing, input, profile.Id, grant.GrantedAt!.Value);
    }

    private async Task<FatturaPaRelatedDocument?> RelatedAsync(Guid orgId, SupplierInvoiceDraft draft,
        FatturaPaParty seller, FatturaPaParty buyer, FiscalDocumentAmounts amounts, CancellationToken ct)
    {
        if (draft.CreditForId is not Guid originalId) return null;
        var original = await Documents(orgId).AsNoTracking().SingleOrDefaultAsync(x => x.Id == originalId, ct);
        if (original == null || original.CreditForId != null || original.Status is not ("delivered" or "preserved")
            || draft.Date < original.IssueDate) throw Conflict("credit_invalid");
        var previous = History(original)[^1];
        if (previous.Sandbox != access.Sandbox || previous.Input.Issuer.VatId != seller.VatId
            || previous.Input.Recipient != buyer) throw Conflict("credit_invalid");
        var notes = await Documents(orgId).AsNoTracking()
            .Where(x => x.CreditForId == originalId && x.Id != draft.Id).ToListAsync(ct);
        if (!InvoiceDraftRules.CreditFits(previous.Input, amounts, notes.Select(x => History(x)[^1].Input).ToList()))
            throw Conflict("credit_invalid");
        return new(original.Number, original.IssueDate);
    }
}

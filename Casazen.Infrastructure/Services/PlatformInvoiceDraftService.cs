using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Casazen.Core.Entities;
using Casazen.Core.Exceptions;
using Casazen.Core.Services;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using static Casazen.Core.Services.PlatformInvoiceSdiStatuses;

namespace Casazen.Infrastructure.Services;

public sealed partial class PlatformInvoiceDraftService(
    AppDbContext db, PlatformBillingSettingsService settings, IFatturaPaXmlBuilder xml,
    IConfiguration config, TimeProvider clock, IPlatformStripeHistory? history = null)
{
    // These queries are for the AdminOnly controller. Ownership comes from the source record once one exists.
    private IQueryable<PlatformInvoice> Bills => db.PlatformInvoices.IgnoreQueryFilters([AppDbContext.TenantQueryFilter]);
    private IQueryable<PlatformInvoiceAttempt> Attempts => db.PlatformInvoiceAttempts.IgnoreQueryFilters([AppDbContext.TenantQueryFilter]).AsNoTracking();
    private DateTime Now => clock.GetUtcNow().UtcDateTime;
    private DateOnly Today => clock.TodayInRomeAsDateOnly();

    private static DomainConflictException Conflict(string code = "platform_draft_conflict") => new(code, "PlatformDraftInvalid");
    private static DomainRuleException Invalid(string code = "platform_draft_invalid") => new(code, "PlatformDraftInvalid");
    private static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    public async Task<PlatformDraftView> GetAsync(Guid? id, Guid? creditForId, Guid? orgId, CancellationToken ct)
    {
        if (id.HasValue && (creditForId.HasValue || orgId.HasValue)) throw Invalid();
        var source = await SourceAsync(id, orgId, creditForId, null, ct);
        var setup = await settings.GetAsync(ct);
        var draft = source.Bill?.DraftJson is { } stored
            ? JsonSerializer.Deserialize<PlatformDraft>(stored) ?? throw Invalid()
            : await PrefillAsync(source, setup.Settings, ct);
        return (await PrepareAsync(draft, source, setup, ct)).View;
    }

    public async Task<PlatformDraftView> PreviewAsync(PlatformDraft draft, CancellationToken ct)
    {
        EnsureShape(draft);
        var source = await SourceAsync(draft.Id, draft.OrgId, draft.CreditForId, draft.Version, ct);
        return (await PrepareAsync(draft, source, await settings.GetAsync(ct), ct)).View;
    }

    public async Task<PlatformDraftView> SaveAsync(PlatformDraft draft, string actor, CancellationToken ct)
    {
        EnsureShape(draft);
        if (draft.OrgId == Guid.Empty || string.IsNullOrWhiteSpace(actor)) throw Invalid();
        await using var tx = await PostgresAdvisoryLocks.BeginLockedTransactionAsync(db, ct,
            (PostgresAdvisoryLocks.Scope.PlatformFiscalInvoice, draft.Id.ToString("N")));
        var source = await SourceAsync(draft.Id, draft.OrgId, draft.CreditForId, draft.Version, ct);
        if (source.RequiresReconciliation && !draft.Reconciled) throw Invalid("duplicate_check");
        var setup = await settings.GetAsync(ct);
        var saved = draft with { Version = Guid.NewGuid() };
        var bill = source.Bill;
        if (bill is null)
        {
            bill = new PlatformInvoice
            {
                Id = draft.Id,
                OrgId = draft.OrgId,
                CreditForId = draft.CreditForId,
                Currency = source.Currency,
                VatTreatment = "unclassified",
                CreatedAt = Now,
            };
            db.PlatformInvoices.Add(bill);
            source = source with { Bill = bill };
        }

        // Taking over a legacy invoice closes the old manual and upload paths under the same advisory lock.
        bill.AutomationKind = source.Kind;
        bill.DraftJson = JsonSerializer.Serialize(saved);
        bill.DraftVersion = saved.Version;
        bill.DraftUpdatedAt = Now;
        bill.DraftUpdatedBy = actor;
        bill.SdiStatus = PlatformInvoiceSdiStatuses.Review;
        bill.SdiStatusUpdatedAt = Now;
        bill.DispatchState = null;
        var prepared = await PrepareAsync(saved, source, setup, ct);
        if (source is { Kind: "manual" or "credit", Previous: null })
            RecordAmounts(bill, prepared.Amounts, saved.Recipient.Country);
        PlatformInvoiceHistory.Append(bill, "saved", actor, Now);
        await db.SaveChangesAsync(ct);
        if (tx is not null) await tx.CommitAsync(ct);
        return prepared.View;
    }

    public async Task IssueAsync(PlatformIssue request, string actor, CancellationToken ct)
    {
        if (!request.Confirm || request.Id == Guid.Empty || request.Version == Guid.Empty ||
            string.IsNullOrWhiteSpace(actor) || string.IsNullOrWhiteSpace(request.PreviewHash)) throw Invalid();

        // Same order as the earlier numbering job. The second lock also serializes settings and credits against the same original.
        await using var tx = await PostgresAdvisoryLocks.BeginLockedTransactionAsync(db, ct,
            (PostgresAdvisoryLocks.Scope.PlatformFiscalInvoice, request.Id.ToString("N")),
            (PostgresAdvisoryLocks.Scope.PlatformFiscalNumber, "CZ"));
        var source = await SourceAsync(request.Id, null, null, null, ct);
        if (source.Bill is not { DraftJson: { } json, SdiStatus: PlatformInvoiceSdiStatuses.Review } bill
            || bill.DraftVersion != request.Version) throw Conflict();
        var saved = JsonSerializer.Deserialize<PlatformDraft>(json) ?? throw Invalid();
        var setup = await settings.GetAsync(ct);
        var prepared = await PrepareAsync(saved, source, setup, ct);
        if (!prepared.View.CanIssue || prepared.View.PreviewHash != request.PreviewHash || prepared.Input is null)
            throw Conflict("platform_preview_changed");

        if (source.Previous is null)
        {
            var last = await Bills.MaxAsync(i => i.FiscalSequence, ct) ?? 0;
            var sequence = checked(Math.Max(last, setup.Settings.LastNumber) + 1);
            var number = FormattableString.Invariant($"{setup.Settings.Series}/{saved.Date.Year}/{sequence:D6}");
            if (number.Length > 20 || await Bills.AnyAsync(i => i.FiscalNumber == number ||
                (i.SdiStatus == ManualIssued && i.SdiTransmissionId == number), ct)) throw Conflict();
            bill.FiscalDate = saved.Date;
            bill.FiscalSequence = sequence;
            bill.FiscalNumber = number;
        }

        var attemptId = Guid.NewGuid();
        var input = prepared.Input with { Number = bill.FiscalNumber!, ProgressivoInvio = SdiFileNames.Progressive(attemptId) };
        var content = xml.Build(input);
        var now = Now;
        db.PlatformInvoiceAttempts.Add(new PlatformInvoiceAttempt
        {
            Id = attemptId,
            InvoiceId = bill.Id,
            OrgId = bill.OrgId,
            IssuerProfileId = PlatformBillingConfiguration.SingletonId,
            InputJson = JsonSerializer.Serialize(input),
            Xml = content,
            XmlHash = Hash(content),
            Revision = (source.Latest?.Revision ?? 0) + 1,
            CorrectedBy = source.Latest is null ? null : actor,
            Status = Ready,
            CreatedAt = now,
        });
        if (source.Kind != "subscription")
            RecordAmounts(bill, prepared.Amounts, input.Recipient.Address.CountryCode);
        bill.SdiStatus = Ready;
        bill.SdiTransmissionId = null;
        bill.SdiError = null;
        bill.SdiStatusUpdatedAt = now;
        bill.AssignedTo = null;
        bill.AssignedAt = null;
        bill.DispatchState = "approved";
        bill.ApprovedAt = now;
        bill.ApprovedBy = actor;
        bill.ApprovedSandbox = setup.Sandbox;
        bill.Receipt = null;
        bill.ReceiptMimeType = null;
        bill.TaxReviewReason = null;
        PlatformInvoiceHistory.Append(bill, "approved", actor, now);
        await db.SaveChangesAsync(ct);
        if (tx is not null) await tx.CommitAsync(ct);
    }

    private static void RecordAmounts(PlatformInvoice bill, FiscalDocumentAmounts? amounts, string? country)
    {
        bill.CustomerCountry = country?.Trim().ToUpperInvariant() is { Length: 2 } iso && iso.All(char.IsAsciiLetter) ? iso : null;
        bill.AmountExVat = amounts?.TaxableBase ?? 0;
        bill.VatAmount = amounts?.VatAmount ?? 0;
        bill.TotalAmount = amounts?.Total ?? 0;
        bill.VatRatePercent = amounts?.Summary.Count == 1 ? amounts.Summary[0].VatRatePercent : null;
        bill.VatTreatment = amounts is null ? "unclassified" : amounts.VatAmount > 0 ? PlatformInvoiceVatTreatments.Taxed : PlatformInvoiceVatTreatments.ZeroTax;
    }
}

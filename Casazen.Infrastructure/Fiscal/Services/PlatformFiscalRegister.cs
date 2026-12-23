using System.Text.Json;
using Casazen.Core.Entities;
using Casazen.Core.Fiscal;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Fiscal.Services;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Services;

public sealed record PlatformFiscalRow(Guid Id, string Kind, string Party, string? Origin, string? Number,
    DateOnly? IssueDate, DateTime CreatedAt, string? Currency, decimal Net, decimal Vat, decimal Total, decimal? CommissionAmount, string Status, string? Problem, bool Assigned, bool Automated,
    DateTime? SdiPreservedAt, string? SdiPreservationReceipt,
    bool HasDraft, Guid? CreditForId, string? DispatchState, bool HasReceipt, bool? ApprovedSandbox)
{
    public decimal? PilotListAmount { get; init; }

    // Where the charge comes from (PlatformInvoiceOrigins): only for staff, a customer reads its own kind.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Source { get; init; }
}
public sealed record PlatformFiscalPage(List<PlatformFiscalRow> Items, int Total);
public sealed record PlatformAttemptRow(Guid Id, int Revision, string Status, string? TransmissionId, string? ErrorCode, DateTime CreatedAt, DateTime? SubmittedAt, DateTime? OutcomeAt);
public sealed record PlatformFiscalDetail(PlatformFiscalRow Invoice, List<PlatformAttemptRow> Attempts, List<CommissionMovement> Movements, bool AssignedToMe);
public sealed record PlatformXml(string Content, string FileName);

public sealed class PlatformFiscalRegister(AppDbContext db)
{
    private IQueryable<PlatformInvoice> Bills(Guid? customer, bool supplier = false)
    {
        var q = db.PlatformInvoices.AsNoTracking();
        if (customer.HasValue) q = q.Where(x => x.ApprovedSandbox != true);
        // The supplier link can differ from the host tenant of the same Auth0 account.
        if (supplier)
            return q.IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
                .Where(x => x.OrgId == customer && x.AutomationKind == "commission" && x.SdiStatus == PlatformInvoiceSdiStatuses.Delivered);
        if (customer.HasValue)
            return q.Where(x => x.OrgId == customer &&
                ((x.AutomationKind == AgencyPilot.Preview && x.SdiStatus == AgencyPilot.Preview) ||
                 ((x.AutomationKind == null || x.AutomationKind == "subscription" ||
                   (x.AutomationKind == "commission" && x.CommissionKey != null && x.CommissionKey.EndsWith(PlatformCommissionKeys.GuaranteeSuffix))) &&
                  (x.SdiStatus == PlatformInvoiceSdiStatuses.Delivered || x.SdiStatus == PlatformInvoiceSdiStatuses.ManualIssued))));
        return q.IgnoreQueryFilters([AppDbContext.TenantQueryFilter]);
    }

    private static IQueryable<PlatformFiscalRow> Rows(IQueryable<PlatformInvoice> q) =>
        q.Select(x => new PlatformFiscalRow(x.Id, x.AutomationKind ?? "subscription", x.Org.Name,
            x.CommissionKey ?? x.StripeInvoiceNumber ?? x.StripeInvoiceId,
            x.FiscalNumber ?? (x.SdiStatus == PlatformInvoiceSdiStatuses.ManualIssued ? x.SdiTransmissionId : null),
            x.FiscalDate, x.CreatedAt, x.Currency, x.AmountExVat, x.VatAmount, x.TotalAmount, x.CommissionAmount,
            x.SdiStatus, x.SdiError ?? x.TaxReviewReason, x.AssignedTo != null, x.AutomationKind != null, x.SdiPreservedAt, x.SdiPreservationReceipt,
            x.DraftJson != null, x.CreditForId, x.DispatchState, x.Receipt != null, x.ApprovedSandbox)
        {
            PilotListAmount = x.AutomationKind == AgencyPilot.Preview ? PilotAmount(x.SourceSnapshot) : null,
            Source = x.Origin ?? x.AutomationKind ?? PlatformInvoiceOrigins.Subscription,
        });

    private static decimal? PilotAmount(string? snapshot)
    {
        if (snapshot is null) return null;
        using var json = JsonDocument.Parse(snapshot);
        return json.RootElement.GetProperty("ListAmount").GetDecimal();
    }

    public async Task<PlatformFiscalPage> ListAsync(Guid? customer, string? kind, string? status, int page, CancellationToken ct, bool supplier = false, string? origin = null, string? state = null)
    {
        var q = Bills(customer, supplier).In(state);
        if (!string.IsNullOrWhiteSpace(origin)) q = q.FromOrigin(origin);
        if (kind == "subscription") q = q.Where(i => i.AutomationKind == null || i.AutomationKind == "subscription" || i.AutomationKind == AgencyPilot.Preview);
        if (kind is "commission" or "manual" or "credit") q = q.Where(i => i.AutomationKind == kind);
        if (status is not null) q = q.Where(i => i.SdiStatus == status);
        var count = await q.CountAsync(ct);
        var result = await Rows(q.OrderByDescending(i => i.CreatedAt).ThenByDescending(i => i.Id).Skip((Math.Clamp(page, 1, 1000000) - 1) * 25).Take(25)).ToListAsync(ct);
        if (customer.HasValue)
            result = result.Select(x => x with
            {
                Origin = supplier ? x.Origin?[..7] : null,
                Source = null,
                Problem = null,
                Assigned = false,
            }).ToList();
        return new(result, count);
    }

    public async Task<PlatformFiscalDetail?> DetailAsync(Guid id, string? actor, CancellationToken ct)
    {
        var q = Bills(null).Where(x => x.Id == id);
        if (await Rows(q).SingleOrDefaultAsync(ct) is not { } bill) return null;
        var meta = await q.Select(x => new { x.AssignedTo, x.SourceSnapshot }).SingleAsync(ct);
        var history = await db.PlatformInvoiceAttempts.IgnoreQueryFilters([AppDbContext.TenantQueryFilter]).AsNoTracking()
            .Where(a => a.InvoiceId == id).OrderBy(a => a.Revision)
            .Select(a => new PlatformAttemptRow(a.Id, a.Revision, a.Status, a.TransmissionId, a.ErrorCode, a.CreatedAt, a.SubmittedAt, a.OutcomeAt)).ToListAsync(ct);
        return new(bill, history, bill.Kind == AgencyPilot.Preview || meta.SourceSnapshot == null ? [] : JsonSerializer.Deserialize<List<CommissionMovement>>(meta.SourceSnapshot) ?? [],
            actor != null && meta.AssignedTo == actor);
    }

    public async Task<PlatformXml?> XmlAsync(Guid id, Guid? customer, int? revision, CancellationToken ct, bool supplier = false)
    {
        if (!await Bills(customer, supplier).AnyAsync(x => x.Id == id, ct)) return null;
        var q = db.PlatformInvoiceAttempts.AsNoTracking().Where(a => a.InvoiceId == id);
        if (supplier || !customer.HasValue) q = q.IgnoreQueryFilters([AppDbContext.TenantQueryFilter]);
        if (customer.HasValue) q = q.Where(a => a.OrgId == customer && a.Status == PlatformInvoiceSdiStatuses.Delivered);
        if (revision.HasValue) q = q.Where(a => a.Revision == revision);
        var file = await q.OrderByDescending(a => a.Revision).Select(a => new { a.Xml, a.Revision }).FirstOrDefaultAsync(ct);
        return file == null ? null : new(file.Xml, $"fattura-{id:N}-v{file.Revision}.xml");
    }
}

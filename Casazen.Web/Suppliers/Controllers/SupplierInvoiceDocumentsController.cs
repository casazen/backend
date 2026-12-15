using System.Text;
using System.Text.Json;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Features;
using Casazen.Core.Services;
using Casazen.Core.Suppliers;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.GuestPortal;
using Casazen.Infrastructure.Services;
using Casazen.Web.Authorization;
using Casazen.Web.BackgroundJobs;
using Casazen.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Web.Controllers;

[ApiController]
[Route("api/supplier/invoicing/documents")]
[Authorize(Policy = CasazenPolicies.Supplier)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class SupplierInvoiceDocumentsController(AppDbContext db, ISupplierOrgContextResolver suppliers,
    SellerElectronicInvoices invoices, IFiscalDelegationService delegation, TimeProvider clock,
    SupplierFreeInvoiceService freeInvoices) : ControllerBase
{
    private IQueryable<ServiceRequestPayment> Payments(Guid orgId) => db.ServiceRequestPayments
        .Where(p => p.SupplierOrgId == orgId && p.ServiceRequest.SupplierOrgId == orgId && p.BillingJson != null)
        .IgnoreQueryFilters([AppDbContext.TenantQueryFilter]);

    private IQueryable<GuestSupplierOrder> GuestOrders(Guid orgId) => db.GuestSupplierOrders
        .Where(o => o.SupplierOrgId == orgId && o.BillingJson != null && o.CustomerBillingJson != null
            && o.StripeSandbox != o.StripeLive && o.StripePaymentIntentId != null);

    [HttpGet]
    public async Task<IActionResult> List(CancellationToken ct, [FromQuery] int page = 1, [FromQuery] Guid? requestId = null)
    {
        if (await suppliers.GetLinkedSupplierOrgIdAsync(ct) is not Guid orgId) return NotFound();
        if (page is < 1 or > 100000) return BadRequest();
        var grant = await delegation.GetAsync(orgId, ct);
        var source = Payments(orgId).AsNoTracking();
        if (db.Database.IsNpgsql())
            source = source.Where(p => EF.Functions.JsonExists(p.BillingJson!, "Documents")
                && !EF.Functions.JsonContains(p.BillingJson!, "{\"Documents\":null}"));
        var orders = GuestOrders(orgId).AsNoTracking();
        if (requestId is Guid id)
        {
            source = source.Where(p => p.ServiceRequestId == id);
            orders = orders.Where(o => o.Id == id);
        }
        var rows = await source.Select(p => new { p.ServiceRequestId, p.PayerKind, p.BillingJson, At = p.CapturedAt ?? p.CreatedAt })
            .Concat(orders.Select(o => new
            {
                ServiceRequestId = o.Id,
                PayerKind = ServicePayerKind.Private,
                o.BillingJson,
                At = o.CreatedAt,
            }))
            .OrderByDescending(p => p.At).ThenBy(p => p.ServiceRequestId)
            .Skip((page - 1) * 100).Take(101).ToListAsync(ct);
        Response.Headers["X-Has-Next"] = rows.Count > 100 ? "true" : "false";
        return Ok(rows.Take(100).SelectMany(p => ServiceBilling.Read(p.BillingJson)!.Documents.Select(d => new
        {
            d.Id,
            d.Number,
            d.Kind,
            d.AmountCents,
            d.Status,
            d.ErrorCode,
            d.PreservationReceipt,
            d.IssuedAt,
            CanDownloadXml = CanDownload(d, grant) || d.ProtectedSubmission != null,
            RequestId = p.ServiceRequestId,
            CanCorrectCustomer = p.PayerKind == ServicePayerKind.Private && d.Kind == "invoice" && d.Status is "blocked" or "rejected",
        })));
    }

    private async Task<(ServiceRequestPayment Payment, ServiceBilling State, SellerDocument Document, GuestSupplierOrder? Guest)?> Find(Guid id, CancellationToken ct)
    {
        if (await suppliers.GetLinkedSupplierOrgIdAsync(ct) is not Guid orgId) return null;
        var payment = await Payments(orgId).Include(p => p.ServiceRequest).Include(p => p.SupplierOrg).Include(p => p.PayerOrg)
            .SingleOrDefaultAsync(p => p.Id == id || db.ServiceRequestPaymentRefunds.Any(r =>
                r.Id == id && r.ServiceRequestPaymentId == p.Id), ct);
        GuestSupplierOrder? guest = null;
        if (payment == null)
        {
            guest = await GuestOrders(orgId).SingleOrDefaultAsync(o => o.Id == id || o.StripeRefundAttempt == id, ct);
            if (guest == null) return null;
            var seller = await db.Orgs.AsNoTracking().SingleAsync(o => o.Id == orgId, ct);
            payment = GuestOrderBilling.ForInvoice(guest, seller);
        }
        if (ServiceBilling.Read(payment.BillingJson) is not { } state ||
            state.Documents.SingleOrDefault(d => d.Id == id) is not { } doc) return null;
        return (payment, state, doc, guest);
    }

    private static bool CanDownload(SellerDocument doc, FiscalDelegationState grant) =>
        doc.Status == "manual" || (doc.Status is "blocked" or "rejected" &&
            (!grant.CanSubmit || grant.GrantedAt != doc.GrantedAt));

    [HttpGet("{id:guid}/xml")]
    public async Task<IActionResult> Download(Guid id, CancellationToken ct)
    {
        if (await Find(id, ct) is not { } row)
        {
            if (await suppliers.GetLinkedSupplierOrgIdAsync(ct) is not Guid orgId ||
                await freeInvoices.DownloadAsync(orgId, id, ct) is not { } archive) return NotFound();
            return File(Encoding.UTF8.GetBytes(archive.Xml), "application/xml", archive.FileName);
        }
        var manual = CanDownload(row.Document, await delegation.GetAsync(row.Payment.SupplierOrgId, ct));
        if (!manual && row.Document.ProtectedSubmission == null) return Conflict();
        try
        {
            var file = manual ? await invoices.BuildAsync(row.Payment, row.State, row.Document, ct, manualExport: true)
                : invoices.Stored(row.Payment, row.Document);
            return File(Encoding.UTF8.GetBytes(file.Xml), "application/xml", file.FileName);
        }
        catch (InvalidOperationException) { return UnprocessableEntity(new { code = "verify_fiscal_data" }); }
    }

    [HttpPost("{id:guid}/retry")]
    [FeatureGate(FeatureFlags.FiscalDocumentIssuance)]
    [FeatureGate(FeatureFlags.SdiSubmission)]
    public async Task<IActionResult> Retry(Guid id, CancellationToken ct)
    {
        if (await Find(id, ct) is not { } row) return NotFound();
        if (row.Document.Status is not ("blocked" or "rejected")) return Conflict();
        var grant = await delegation.GetAsync(row.Payment.SupplierOrgId, ct);
        if (!grant.CanSubmit || grant.GrantedAt != row.Document.GrantedAt
            || !await invoices.IsActiveAsync(row.Payment.SupplierOrgId, ct)) return Forbid();
        row.Document.Retry();
        row.Payment.BillingJson = JsonSerializer.Serialize(row.State);
        row.Payment.BillingNextAttemptAt = clock.GetUtcNow().UtcDateTime;
        if (row.Guest is { } guest)
        {
            guest.BillingJson = row.Payment.BillingJson;
            guest.BillingNextAttemptAt = row.Payment.BillingNextAttemptAt;
        }
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateConcurrencyException) { return Conflict(); }
        return Accepted();
    }

    [HttpGet("free")]
    public async Task<IActionResult> Free(CancellationToken ct, [FromQuery] int page = 1)
    {
        if (await suppliers.GetLinkedSupplierOrgIdAsync(ct) is not Guid orgId) return NotFound();
        if (page is < 1 or > 100000) return BadRequest();
        var (rows, hasNext) = await freeInvoices.ListAsync(orgId, page, ct);
        Response.Headers["X-Has-Next"] = hasNext ? "true" : "false";
        return Ok(rows);
    }

    [HttpGet("free/{id:guid}")]
    [FeatureGate(FeatureFlags.FiscalDocumentIssuance)]
    [FeatureGate(FeatureFlags.SdiSubmission)]
    public async Task<IActionResult> FreeDraft(Guid id, CancellationToken ct)
    {
        if (await suppliers.GetLinkedSupplierOrgIdAsync(ct) is not Guid orgId) return NotFound();
        var draft = await freeInvoices.DraftAsync(orgId, id, ct);
        return draft is null ? NotFound() : Ok(draft);
    }

    [HttpPost("free/preview")]
    [FeatureGate(FeatureFlags.FiscalDocumentIssuance)]
    [FeatureGate(FeatureFlags.SdiSubmission)]
    [RequestSizeLimit(256 * 1024)]
    public async Task<IActionResult> Preview([FromBody] SupplierInvoiceDraft draft, CancellationToken ct)
    {
        if (await suppliers.GetLinkedSupplierOrgIdAsync(ct) is not Guid orgId) return NotFound();
        return Ok(await freeInvoices.PreviewAsync(orgId, draft, ct));
    }

    [HttpPost("free/issue")]
    [FeatureGate(FeatureFlags.FiscalDocumentIssuance)]
    [FeatureGate(FeatureFlags.SdiSubmission)]
    [RequestSizeLimit(256 * 1024)]
    public async Task<IActionResult> Issue([FromBody] SupplierInvoiceIssue issue, CancellationToken ct)
    {
        if (await suppliers.GetLinkedSupplierOrgIdAsync(ct) is not Guid orgId || User.GetUserId() is not { } actor)
            return NotFound();
        await freeInvoices.IssueAsync(orgId, issue, actor, ct);
        return Accepted();
    }
}

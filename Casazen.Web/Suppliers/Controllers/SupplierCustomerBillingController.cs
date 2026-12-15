using Casazen.Core.Entities.Enums;
using Casazen.Core.Features;
using Casazen.Core.Services;
using Casazen.Core.Suppliers;
using Casazen.Infrastructure.Data;
using Casazen.Web.Authorization;
using Casazen.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Web.Controllers;

[ApiController]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[Route("api/supplier/requests")]
[Authorize(Policy = CasazenPolicies.Supplier)]
public sealed class SupplierCustomerBillingController(
    AppDbContext db, ISupplierOrgContextResolver supplierOrgContextResolver, IFiscalDelegationService delegation) : ControllerBase
{
    public sealed record Correction(Guid DocumentId, string? FullName, string? Email, PrivateCustomerBillingInput? Billing);

    /// <summary>Replace only this order's recipient after rejection. Never disclose or mutate the customer's contact profile.</summary>
    [HttpPut("{id:guid}/customer-billing")]
    [FeatureGate(FeatureFlags.FiscalDocumentIssuance)]
    [FeatureGate(FeatureFlags.SdiSubmission)]
    public async Task<IActionResult> Correct(Guid id, [FromBody] Correction correction, CancellationToken cancellationToken)
    {
        var orgId = await supplierOrgContextResolver.GetLinkedSupplierOrgIdAsync(cancellationToken);
        if (orgId is null || User.GetUserId() is null)
            return NotFound();

        var recipient = PrivateCustomerBilling.ForCorrection(correction.Billing, correction.FullName, correction.Email);
        if (recipient is null || correction.DocumentId == Guid.Empty)
            return UnprocessableEntity();

        var entry = await db.ServiceRequestPayments
            .Where(p => p.ServiceRequestId == id && p.SupplierOrgId == orgId && p.PayerOrgId == null && p.PayerKind == ServicePayerKind.Private
                && p.Status != ServicePaymentStatus.Canceled && p.ServiceRequest.SupplierOrgId == orgId
                && p.ServiceRequest.OrgId == orgId && p.ServiceRequest.RentalContext == ServiceRequestRentalContext.Showcase
                && p.ServiceRequest.Customer != null && p.ServiceRequest.Customer.OrgId == orgId
                && p.ServiceRequest.Customer.AnonymizedAt == null)
            .IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
            .Include(p => p.ServiceRequest)
            .SingleOrDefaultAsync(cancellationToken);
        if (entry is null)
        {
            var order = await db.GuestSupplierOrders.SingleOrDefaultAsync(o =>
                o.Id == id && o.SupplierOrgId == orgId && o.CustomerBillingJson != null && o.BillingJson != null, cancellationToken);
            if (order is null) return NotFound();
            if (ServiceBilling.Read(order.BillingJson)?.Documents.SingleOrDefault(d => d.Id == correction.DocumentId
                && d.Kind == "invoice" && d.Status is "rejected" or "blocked") is not { } guestDocument) return Conflict();
            var guestGrant = await delegation.GetAsync(orgId.Value, cancellationToken);
            if (!guestGrant.CanSubmit || guestGrant.GrantedAt != guestDocument.GrantedAt) return Forbid();
            order.CustomerBillingJson = System.Text.Json.JsonSerializer.Serialize(recipient);
            try { await db.SaveChangesAsync(cancellationToken); }
            catch (DbUpdateConcurrencyException) { return Conflict(); }
            return NoContent();
        }

        if (ServiceBilling.Read(entry.BillingJson)?.Documents.SingleOrDefault(d => d.Id == correction.DocumentId
                && d.Kind == "invoice" && d.Status is "rejected" or "blocked") is not { } document)
            return Conflict();
        var grant = await delegation.GetAsync(orgId.Value, cancellationToken);
        if (!grant.CanSubmit || grant.GrantedAt != document.GrantedAt) return Forbid();

        entry.ServiceRequest.CustomerBilling = recipient;
        // Include the billing concurrency token in the same commit, so a supplier cannot
        // overwrite the recipient after another session has already retried the document.
        db.Entry(entry).Property(p => p.BillingJson).IsModified = true;
        try { await db.SaveChangesAsync(cancellationToken); }
        catch (DbUpdateConcurrencyException) { return Conflict(); }
        return NoContent();
    }
}

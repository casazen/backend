using Casazen.Core.Entities.Enums;
using Casazen.Core.Features;
using Casazen.Core.Services;
using Casazen.Infrastructure.Services;
using Casazen.Web.Authorization;
using Casazen.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Casazen.Web.Controllers;

[ApiController]
[FeatureGate(FeatureFlags.FiscalDocumentIssuance)]
[FeatureGate(FeatureFlags.SdiSubmission)]
[FeatureGate(FeatureFlags.SdiChannelChoice)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[RequestSizeLimit(4096)]
public sealed class WorkspaceSdiModuleController(
    IOrgContextResolver host, ISupplierOrgContextResolver supplier, WorkspaceSdiBillingService billing) : ControllerBase
{
    public sealed record Confirmation(Guid IssuerProfileId, string Kind, string Version, string? Plan = null);

    [HttpGet("api/billing/sdi-module")]
    [Authorize(Policy = CasazenPolicies.OrgBillingAdmin)]
    public async Task<IActionResult> HostOffer([FromQuery] Guid? issuerProfileId, CancellationToken ct) =>
        await Offer(await host.GetOrProvisionOrgIdAsync(ct), OrgType.Host, issuerProfileId, ct);

    [HttpGet("api/supplier/billing/sdi-module")]
    [Authorize(Policy = CasazenPolicies.Supplier)]
    public async Task<IActionResult> SupplierOffer([FromQuery] Guid? issuerProfileId, CancellationToken ct) =>
        await Offer(await supplier.GetLinkedSupplierOrgIdAsync(ct), OrgType.Supplier, issuerProfileId, ct);

    [HttpPost("api/billing/sdi-module/checkout")]
    [Authorize(Policy = CasazenPolicies.OrgBillingAdmin)]
    public async Task<IActionResult> HostCheckout(Confirmation confirmation, CancellationToken ct) =>
        await Checkout(await host.GetOrProvisionOrgIdAsync(ct), OrgType.Host, confirmation, ct);

    [HttpPost("api/supplier/billing/sdi-module/checkout")]
    [Authorize(Policy = CasazenPolicies.Supplier)]
    public async Task<IActionResult> SupplierCheckout(Confirmation confirmation, CancellationToken ct) =>
        await Checkout(await supplier.GetLinkedSupplierOrgIdAsync(ct), OrgType.Supplier, confirmation, ct);

    [HttpPost("api/supplier/billing/sdi-module/portal")]
    [Authorize(Policy = CasazenPolicies.Supplier)]
    public async Task<IActionResult> SupplierPortal(CancellationToken ct)
    {
        if (await supplier.GetLinkedSupplierOrgIdAsync(ct) is not Guid id) return NotFound();
        try { return Ok(new { url = await billing.SupplierPortalAsync(id, ct) }); }
        catch (Stripe.StripeException) { return StatusCode(503, new { code = "billing_unavailable" }); }
    }

    private async Task<IActionResult> Offer(Guid? id, OrgType type, Guid? profileId, CancellationToken ct) =>
        id is null ? NotFound() : Ok(await billing.OfferAsync(id.Value, type, profileId, ct));

    private async Task<IActionResult> Checkout(Guid? id, OrgType type, Confirmation confirmation, CancellationToken ct)
    {
        if (id is null) return NotFound();
        try
        {
            var url = await billing.StartAsync(id.Value, type, confirmation.IssuerProfileId, confirmation.Kind, confirmation.Version, ct, confirmation.Plan);
            return Ok(new { url });
        }
        catch (BillingGateClosedException) { return Conflict(new { code = "billing_gate_closed" }); }
        catch (Stripe.StripeException) { return StatusCode(503, new { code = "billing_unavailable" }); }
    }
}

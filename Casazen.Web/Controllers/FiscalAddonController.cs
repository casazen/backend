using Casazen.Core.Entities.Enums;
using Casazen.Core.Services;
using Casazen.Infrastructure.Services;
using Casazen.Web.Authorization;
using Casazen.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Casazen.Web.Controllers;

[ApiController]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class FiscalAddonController(
    IOrgContextResolver host, ISupplierOrgContextResolver supplier, FiscalAddonService addon, SdiQuotaService quotas) : ControllerBase
{
    public sealed record Confirmation(string Version);
    public sealed record TopUp(DateOnly Period, Guid RequestId);

    [HttpGet("api/billing/fiscal-addon/quota")]
    [Authorize(Policy = CasazenPolicies.OrgBillingAdmin)]
    public async Task<IActionResult> HostQuota(CancellationToken ct) =>
        await Quota(await host.GetOrProvisionOrgIdAsync(ct), OrgType.Host, ct);

    [HttpGet("api/supplier/billing/fiscal-addon/quota")]
    [Authorize(Policy = CasazenPolicies.Supplier)]
    public async Task<IActionResult> SupplierQuota(CancellationToken ct) =>
        await Quota(await supplier.GetLinkedSupplierOrgIdAsync(ct), OrgType.Supplier, ct);

    [HttpPost("api/billing/fiscal-addon/quota/top-up")]
    [Authorize(Policy = CasazenPolicies.OrgBillingAdmin)]
    public async Task<IActionResult> HostTopUp(TopUp input, CancellationToken ct) =>
        await Checkout(await host.GetOrProvisionOrgIdAsync(ct), OrgType.Host, input, ct);

    [HttpPost("api/supplier/billing/fiscal-addon/quota/top-up")]
    [Authorize(Policy = CasazenPolicies.Supplier)]
    public async Task<IActionResult> SupplierTopUp(TopUp input, CancellationToken ct) =>
        await Checkout(await supplier.GetLinkedSupplierOrgIdAsync(ct), OrgType.Supplier, input, ct);

    private async Task<IActionResult> Quota(Guid? id, OrgType type, CancellationToken ct) =>
        id.HasValue && await quotas.GetAsync(id.Value, type, ct) is { } result ? Ok(result) : NotFound();

    private async Task<IActionResult> Checkout(Guid? id, OrgType type, TopUp input, CancellationToken ct)
    {
        if (id is null) return NotFound();
        try
        {
            return Ok(new { url = await quotas.CheckoutAsync(id.Value, type, input.Period, input.RequestId, ct) });
        }
        catch (BillingGateClosedException) { return Conflict(new { code = "billing_gate_closed" }); }
        catch (Stripe.StripeException) { return StatusCode(503, new { code = "billing_unavailable" }); }
    }

    [HttpGet("api/billing/fiscal-addon")]
    [Authorize(Policy = CasazenPolicies.OrgBillingAdmin)]
    public async Task<IActionResult> HostOffer(CancellationToken ct) =>
        await Offer(await host.GetOrProvisionOrgIdAsync(ct), OrgType.Host, ct);

    [HttpGet("api/supplier/billing/fiscal-addon")]
    [Authorize(Policy = CasazenPolicies.Supplier)]
    public async Task<IActionResult> SupplierOffer(CancellationToken ct) =>
        await Offer(await supplier.GetLinkedSupplierOrgIdAsync(ct), OrgType.Supplier, ct);

    [HttpPost("api/billing/fiscal-addon")]
    [Authorize(Policy = CasazenPolicies.OrgBillingAdmin)]
    public async Task<IActionResult> ActivateHost(Confirmation confirmation, CancellationToken ct) =>
        await Activate(await host.GetOrProvisionOrgIdAsync(ct), OrgType.Host, confirmation, ct);

    [HttpPost("api/supplier/billing/fiscal-addon")]
    [Authorize(Policy = CasazenPolicies.Supplier)]
    public async Task<IActionResult> ActivateSupplier(Confirmation confirmation, CancellationToken ct) =>
        await Activate(await supplier.GetLinkedSupplierOrgIdAsync(ct), OrgType.Supplier, confirmation, ct);

    private async Task<IActionResult> Offer(Guid? id, OrgType type, CancellationToken ct) =>
        id is null ? NotFound() : Ok(new { offer = await addon.GetOfferAsync(id.Value, type, ct) });

    private async Task<IActionResult> Activate(Guid? id, OrgType type, Confirmation confirmation, CancellationToken ct)
    {
        if (id is null) return NotFound();
        try
        {
            return Ok(new { url = await addon.ActivateAsync(id.Value, type, confirmation.Version, ct) });
        }
        catch (BillingGateClosedException) { return Conflict(new { code = "billing_gate_closed" }); }
        catch (Stripe.StripeException) { return StatusCode(503, new { code = "billing_unavailable" }); }
    }
}

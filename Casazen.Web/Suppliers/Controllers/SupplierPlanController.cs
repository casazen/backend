using Casazen.Core.Services;
using Casazen.Infrastructure.Services;
using Casazen.Web.Authorization;
using Casazen.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Casazen.Web.Controllers;

[ApiController]
[Authorize(Policy = CasazenPolicies.Supplier)]
[Route("api/supplier/plan")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class SupplierPlanController(ISupplierOrgContextResolver supplier, SupplierPlanService plans) : ControllerBase
{
    public sealed record Selection(string Plan, bool Ai, Guid RequestId);

    [HttpGet]
    public async Task<IActionResult> Get(CancellationToken ct) =>
        await supplier.GetLinkedSupplierOrgIdAsync(ct) is Guid id && await plans.GetAsync(id, ct) is { } plan
            ? Ok(plan) : NotFound();

    [HttpPost("checkout")]
    public async Task<IActionResult> Checkout(Selection input, CancellationToken ct)
    {
        if (await supplier.GetLinkedSupplierOrgIdAsync(ct) is not Guid id) return NotFound();
        try { return Ok(new { url = await plans.CheckoutAsync(id, input.Plan, input.Ai, input.RequestId, ct) }); }
        catch (BillingGateClosedException) { return Conflict(new { code = "billing_gate_closed" }); }
        catch (Stripe.StripeException) { return StatusCode(503, new { code = "billing_unavailable" }); }
    }
}

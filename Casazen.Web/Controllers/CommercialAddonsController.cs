using Casazen.Core.Features;
using Casazen.Core.Services;
using Casazen.Infrastructure.Services;
using Casazen.Web.Authorization;
using Casazen.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Casazen.Web.Controllers;

[ApiController, Route("api/billing/addons"), Authorize(Policy = CasazenPolicies.OrgBillingAdmin)]
public sealed class CommercialAddonsController(IOrgContextResolver orgContext, IBillingEntryGate billingGate,
    CommercialAddonPurchaseService purchases) : ControllerBase
{
    [HttpPost("{code}")]
    public Task<ActionResult<CommercialAddonPurchaseResult>> Purchase(string code, [FromBody] CommercialAddonQuote quote, CancellationToken ct) =>
        ChangeAsync((orgId, userId) => purchases.PurchaseAsync(orgId, userId, code, quote, ct), ct);

    [HttpPost("~/api/billing/base31/properties")]
    [FeatureGate(FeatureFlags.Base31Checkout)]
    public Task<ActionResult<CommercialAddonPurchaseResult>> Properties([FromBody] Base31PropertiesQuote quote, CancellationToken ct) =>
        ChangeAsync((orgId, _) => purchases.ChangePropertiesAsync(orgId, quote, ct), ct);

    private async Task<ActionResult<CommercialAddonPurchaseResult>> ChangeAsync(
        Func<Guid, string, Task<CommercialAddonPurchaseResult>> change, CancellationToken ct)
    {
        if (User.GetUserId() is not { Length: > 0 } userId) return Unauthorized();
        var orgId = await orgContext.GetOrProvisionOrgIdAsync(ct);
        if (orgId is null) return this.ApiProblem(404, ProblemCodes.NotFound, "NoOrganizationAssigned");
        try
        {
            await billingGate.AssertCanChargeAsync(ct);
        }
        catch (BillingGateClosedException)
        {
            return this.ApiProblem(409, "billing_gate_closed", "BillingNotAvailable");
        }

        return Ok(await change(orgId.Value, userId));
    }
}

using Casazen.Core.Exceptions;
using Casazen.Core.Services;
using Casazen.Web.Authorization;
using Casazen.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Casazen.Web.Controllers;

public sealed record OrgAddonDto(
    string Code,
    string Context,
    string State,
    string? Reason,
    bool IncludedInPlan,
    decimal? PriceMonthly,
    decimal? PricePerPropertyMonthly,
    string Currency,
    IReadOnlyList<string> Requires,
    int? IncludedMonthlySends)
{
    public static OrgAddonDto From(OrgAddonOffer offer) =>
        new(offer.Code, offer.Context, offer.State, offer.Reason, offer.IncludedInPlan, offer.PriceMonthly, offer.PricePerPropertyMonthly, "EUR", offer.Requires, offer.IncludedMonthlySends);
}

public sealed record OrgAddonPurchaseDto(string Code, string[] EnabledAddons);

/// <summary>
/// The add-ons of the org's subscription (the workspace's, never a property's): what each costs and whether it is on, and the purchase of one that is not, which adds its
/// monthly price to the subscription the org already pays. Reading is for who can read the Marketplace (it shows the prices); buying is for the billing admin.
/// </summary>
[ApiController]
[Route("api/billing/addons")]
public sealed class OrgAddonsController(
    IOrgContextResolver orgContextResolver,
    IOrgAddonService addons,
    IBillingEntryGate billingEntryGate) : ControllerBase
{
    /// <response code="200">The add-ons of the offer the org may use; empty when the org has none to buy.</response>
    [HttpGet]
    [Authorize(Policy = CasazenPolicies.OtaRead)]
    public async Task<ActionResult<IReadOnlyList<OrgAddonDto>>> List(CancellationToken ct)
    {
        if (await orgContextResolver.GetOrProvisionOrgIdAsync(ct) is not { } orgId)
            return this.ApiProblem(StatusCodes.Status404NotFound, ProblemCodes.NotFound, "NoOrganizationAssigned");

        Response.Headers.CacheControl = "private, no-store";
        return Ok((await addons.ListAsync(orgId, ct)).Select(OrgAddonDto.From).ToList());
    }

    /// <response code="200">The add-on is on; the add-ons the org uses now.</response>
    /// <response code="404"><c>addon_unknown</c>.</response>
    /// <response code="409"><c>addon_already_active</c>, <c>addon_no_subscription</c>, <c>billing_gate_closed</c>.</response>
    /// <response code="422"><c>addon_plan_too_low</c>, <c>addon_not_self_service</c>, <c>addon_not_offered</c>, <c>addon_requires_other</c>.</response>
    [HttpPost("{code}")]
    [Authorize(Policy = CasazenPolicies.OrgBillingAdmin)]
    public async Task<ActionResult<OrgAddonPurchaseDto>> Purchase(string code, CancellationToken ct)
    {
        if (await orgContextResolver.GetOrProvisionOrgIdAsync(ct) is not { } orgId)
            return this.ApiProblem(StatusCodes.Status404NotFound, ProblemCodes.NotFound, "NoOrganizationAssigned");

        try
        {
            await billingEntryGate.AssertCanChargeAsync(ct);
        }
        catch (BillingGateClosedException)
        {
            return this.ApiProblem(StatusCodes.Status409Conflict, "billing_gate_closed", "BillingNotAvailable");
        }

        Response.Headers.CacheControl = "private, no-store";
        var enabled = await addons.PurchaseAsync(orgId, code?.Trim() ?? string.Empty, ct);
        return Ok(new OrgAddonPurchaseDto(code!.Trim(), [.. enabled]));
    }
}

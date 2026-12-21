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

/// <summary>
/// Recurring prices and availability of workspace add-ons in the Marketplace.
/// </summary>
[ApiController]
[Route("api/billing/addons")]
public sealed class OrgAddonsController(
    IOrgContextResolver orgContextResolver,
    IOrgAddonService addons) : ControllerBase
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
}

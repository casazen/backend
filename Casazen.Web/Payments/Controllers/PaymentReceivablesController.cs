using Casazen.Core.Authorization;
using Casazen.Core.Features;
using Casazen.Core.Payments.Contracts;
using Casazen.Core.Payments.Services;
using Casazen.Core.Services;
using Casazen.Web.Authorization;
using Casazen.Web.Infrastructure;
using Casazen.Web.Payments.DTOs;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Casazen.Web.Payments.Controllers;

[ApiController]
[Route("api/payments/receivables")]
[FeatureGate(FeatureFlags.PaymentReceivables)]
[Authorize(Policy = CasazenPolicies.PaymentRead)]
public class PaymentReceivablesController(
    IPaymentReceivablesService receivables,
    IHostResourceLookup hostResources,
    IAuthorizationService authorizationService,
    IOrgContextResolver orgContextResolver,
    IHostScopeResolver hostScopeResolver) : ControllerBase
{
    public const string InvalidFilterCode = "payment_receivables_invalid_filter";

    [HttpGet]
    [ProducesResponseType(typeof(PaymentReceivablePageDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<PaymentReceivablePageDto>> List(
        [FromQuery] Guid? propertyId = null,
        [FromQuery] string? filter = null,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = PaymentReceivableQuery.DefaultPageSize)
    {
        var ct = HttpContext.RequestAborted;
        if (!PaymentReceivableDtoNames.TryParseFilter(filter, out var parsed))
            return this.ApiProblem(StatusCodes.Status400BadRequest, InvalidFilterCode, "PaymentReceivablesInvalidFilter");

        if (propertyId is { } property
            && (await hostResources.ForPropertyAsync(property, ct) is not { } resource
                || !await authorizationService.IsAuthorizedAsync(User, resource, PaymentOperations.Read)))
        {
            return NotFound();
        }

        var orgId = await orgContextResolver.GetOrProvisionOrgIdAsync(ct);
        if (orgId is null || await hostScopeResolver.ResolveHostScopeAsync(User, orgId.Value, ct) is not { } scope)
            return Unauthorized();

        var query = new PaymentReceivableQuery(
            propertyId, parsed, Math.Clamp(page, 1, PaymentListPage.MaxPage), Math.Clamp(pageSize, 1, PaymentReceivableQuery.MaxPageSize));
        return Ok(PaymentReceivablePageDto.From(await receivables.ListAsync(scope, query, ct)));
    }
}

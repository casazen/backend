using Casazen.Core.Authorization;
using Casazen.Core.Features;
using Casazen.Core.Owners.Contracts;
using Casazen.Core.Owners.Services;
using Casazen.Web.Authorization;
using Casazen.Web.Infrastructure;
using Casazen.Web.Owners.DTOs;
using Casazen.Web.Resources;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;

namespace Casazen.Web.Owners.Controllers;

[ApiController]
[Route("api")]
[Authorize(Policy = CasazenPolicies.AgencyStatementView)]
[FeatureGate(FeatureFlags.OwnerMonthlyStatement)]
[PrivateAnswer]
public sealed class OwnerMonthlyStatementsController(
    IOwnerMonthlyStatementService statements,
    IOrgContextResolver orgContextResolver,
    IHostScopeResolver hostScopeResolver,
    IStringLocalizer<SharedResources> t) : ControllerBase
{
    [HttpGet("owners/{ownerId:guid}/statements/{period}")]
    [ProducesResponseType(typeof(OwnerMonthlyStatementDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Statement(Guid ownerId, string period, CancellationToken ct)
    {
        if (await OrgAsync(ct) is not { } orgId)
            return Forbid();
        var (year, month) = OwnerMonthlyStatementRules.ParsePeriod(period);
        var statement = await statements.GetStatementAsync(orgId, ownerId, year, month, OwnerStatementAudience.Agency, null, ct);
        return Ok(OwnerMonthlyStatementDto.From(statement, kind => t[$"OwnerMonthlyLine{kind}"].Value));
    }

    [HttpGet("owner-accounting/payout-schedule")]
    [ProducesResponseType(typeof(OwnerPayoutSchedule), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> PayoutSchedule([FromQuery] DateOnly? from, [FromQuery] DateOnly? to, [FromQuery] Guid? ownerId, CancellationToken ct)
    {
        if (await OrgAsync(ct) is not { } orgId)
            return Forbid();
        return Ok(await statements.GetPayoutScheduleAsync(orgId, from, to, ownerId, ct));
    }

    [HttpGet("owner-accounting/property-balances")]
    [ProducesResponseType(typeof(IReadOnlyList<OwnerPropertyBalance>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> PropertyBalances([FromQuery] Guid? ownerId, CancellationToken ct)
    {
        if (await OrgAsync(ct) is not { } orgId)
            return Forbid();
        return Ok(await statements.GetPropertyBalancesAsync(orgId, ownerId, ct));
    }

    // Owner money is read org-wide only, like the rest of the owner accounting: a caller scoped to some properties is refused.
    private Task<Guid?> OrgAsync(CancellationToken ct) => HostCallerResolver.OrgWideAsync(User, orgContextResolver, hostScopeResolver, ct);
}

using Casazen.Core.Features;
using Casazen.Core.Owners.Contracts;
using Casazen.Core.Owners.Services;
using Casazen.Core.Services;
using Casazen.Web.Authorization;
using Casazen.Web.Configuration;
using Casazen.Web.Infrastructure;
using Casazen.Web.Owners.DTOs;
using Casazen.Web.Resources;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Options;

namespace Casazen.Web.Owners.Controllers;

[ApiController]
[Route("api/owner-portal/monthly-statements")]
[Authorize(Policy = CasazenPolicies.OwnerPortal)]
[FeatureGate(FeatureFlags.AgencyTier)]
[FeatureGate(FeatureFlags.OwnerMonthlyStatement)]
[PrivateAnswer]
[EnableRateLimiting(RateLimitPolicies.OwnerPortalRead)]
public sealed class OwnerPortalMonthlyStatementsController(
    IOwnerPortalAccessResolver accessResolver,
    IOwnerPortalMonthlyStatementService statements,
    IStringLocalizer<SharedResources> t,
    IOptions<Auth0Options> auth0Options) : ControllerBase
{
    private readonly string? _customClaimNamespace = auth0Options.Value.CustomClaimNamespace;

    [HttpGet("{period}")]
    [ProducesResponseType(typeof(OwnerPortalMonthlyStatementsDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Get(string period, CancellationToken ct)
    {
        if (User.GetOwnerUserId(_customClaimNamespace) is not { } ownerUserId)
            return Unauthorized();
        var (year, month) = OwnerMonthlyStatementRules.ParsePeriod(period);
        var access = await accessResolver.ResolveAsync(ownerUserId, ct);
        var page = await statements.GetAsync(access, year, month, ct);
        return Ok(OwnerPortalMonthlyStatementsDto.From(page, kind => t[$"OwnerMonthlyLine{kind}"].Value));
    }
}

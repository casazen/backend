using Casazen.Core.Features;
using Casazen.Core.Services;
using Casazen.Core.Utilities;
using Casazen.Web.Authorization;
using Casazen.Web.DTOs.Admin;
using Casazen.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Casazen.Web.Controllers;

/// <summary>
/// For the platform admin: how many files CasaZen sent to the SDI intermediary for each organization in a month, to reconcile the intermediary's bill with the subscriptions of
/// the organizations that chose CasaZen's channel (decision of the product owner, 2026-12-04). Behind <c>Features:SdiChannelChoice</c> (404 while it is off).
/// </summary>
[ApiController]
[Route("api/admin/sdi-usage")]
[Authorize(Policy = CasazenPolicies.AdminOnly)]
[FeatureGate(FeatureFlags.SdiChannelChoice)]
public class AdminSdiUsageController(ISdiChannelService channels, TimeProvider timeProvider, Casazen.Infrastructure.Services.SdiQuotaService? quotas = null) : ControllerBase
{
    /// <summary>
    /// The month <paramref name="year"/>-<paramref name="month"/> (Europe/Rome; both absent: the current month): <c>{ year, month, attempts, accepted, organizations: [{ orgId, orgName,
    /// channel, attempts, accepted, refused }] }</c>. 400 for a month that does not exist.
    /// </summary>
    [HttpGet]
    [ProducesResponseType(typeof(SdiUsageDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<SdiUsageDto>> Get([FromQuery] int? year, [FromQuery] int? month, CancellationToken cancellationToken)
    {
        var today = RomeCalendar.DateInRome(timeProvider.GetUtcNow().UtcDateTime);
        var y = year ?? today.Year;
        var m = month ?? today.Month;
        if (y is < 2000 or > 9999 || m is < 1 or > 12 || (year is null) != (month is null))
            return this.ApiProblem(StatusCodes.Status400BadRequest, ProblemCodes.ValidationError, "SdiUsageMonthInvalid");

        var rows = await channels.UsageAsync(y, m, cancellationToken);
        var usage = SdiUsageDto.From(y, m, rows);
        if (quotas == null) return Ok(usage);
        var balances = await quotas.StaffAsync(rows.Select(r => r.OrgId).ToArray(), new DateOnly(y, m, 1), cancellationToken);
        return Ok(usage with { Organizations = usage.Organizations.Select(row => row with { Quota = balances.GetValueOrDefault(row.OrgId) }).ToArray() });
    }
}

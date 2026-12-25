using System.Globalization;
using Casazen.Core.Authorization;
using Casazen.Core.Features;
using Casazen.Core.Multitenancy;
using Casazen.Core.Owners.Contracts;
using Casazen.Web.Agents.Support;
using Casazen.Web.Authorization;
using Casazen.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Casazen.Web.Agents.Controllers;

/// <summary>The files an agent prepared. The address says only what the person asked for: the amounts are read, with the rights of who opens it, when it is opened.</summary>
[ApiController]
[Route("api/agents/reports")]
[Authorize(Policy = CasazenPolicies.AgencyStatementView)]
[FeatureGate(FeatureFlags.AgentEngine)]
[FeatureGate(FeatureFlags.OwnerMonthlyStatement)]
[PrivateAnswer]
public sealed class AgentReportsController(
    IOwnerPaymentsReportService reports, IOrgContextResolver orgContextResolver, IHostScopeResolver hostScopeResolver, ITenantContext tenant) : AgentControllerBase(tenant)
{
    [HttpGet("owner-payments")]
    [RecordsExport("owner-payments")]
    [ProducesResponseType(typeof(FileContentResult), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> OwnerPayments(
        [FromQuery] Guid? owner, [FromQuery] string? from, [FromQuery] string? to, [FromQuery] string? parts, [FromQuery] string? format, CancellationToken ct)
    {
        // The money of the owners is read org-wide only, like its pages.
        if (await HostCallerResolver.OrgWideAsync(User, orgContextResolver, hostScopeResolver, ct) is not { } orgId)
            return Forbid();

        var request = OwnerPaymentsReportRequest.Of(owner, from, to, parts?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries), format);
        var file = await reports.BuildAsync(orgId, request, CultureInfo.CurrentUICulture.TwoLetterISOLanguageName, ct);
        return File(file.Content, file.ContentType, file.FileName);
    }
}

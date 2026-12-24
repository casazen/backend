using Casazen.Core.Authorization;
using Casazen.Core.Dashboard.Contracts;
using Casazen.Web.Authorization;
using Casazen.Web.Dashboard.DTOs;
using Casazen.Web.Dashboard.Support;
using Casazen.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Casazen.Web.Dashboard.Controllers;

[Authorize(Policy = CasazenPolicies.PaymentRead)]
public sealed class ReportSuiteOverviewController(
    IReportOverviewService reports,
    IReportSuiteReader reader,
    IOrgContextResolver orgContextResolver,
    IHostScopeResolver hostScopeResolver,
    IAuthorizationService authorization) : ReportSuiteControllerBase(reader, orgContextResolver, hostScopeResolver)
{
    [HttpGet("overview")]
    [ProducesResponseType(typeof(ReportOverviewDto), StatusCodes.Status200OK)]
    public async Task<IActionResult> Overview([FromQuery] ReportSuiteRequest request, CancellationToken cancellationToken)
    {
        // With the revenue beside it, the share of the agency tells what the owners are owed.
        var ownersHidden = !(await authorization.AuthorizeAsync(User, CasazenPolicies.AgencyStatementView)).Succeeded;
        return await ViewAsync(
            request,
            async context => new ReportOverviewDto(ReportSuiteFrameDto.Of(context), await reports.GetAsync(context, ownersHidden, cancellationToken)),
            cancellationToken);
    }
}

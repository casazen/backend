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
    IHostScopeResolver hostScopeResolver) : ReportSuiteControllerBase(reader, orgContextResolver, hostScopeResolver)
{
    [HttpGet("overview")]
    [ProducesResponseType(typeof(ReportOverviewDto), StatusCodes.Status200OK)]
    public Task<IActionResult> Overview([FromQuery] ReportSuiteRequest request, CancellationToken cancellationToken) =>
        ViewAsync(
            request,
            async context => new ReportOverviewDto(ReportSuiteFrameDto.Of(context), await reports.GetAsync(context, cancellationToken)),
            cancellationToken);
}

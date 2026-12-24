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
public sealed class ReportSuiteRevenueController(
    IReportRevenueService reports,
    IReportSuiteReader reader,
    IOrgContextResolver orgContextResolver,
    IHostScopeResolver hostScopeResolver) : ReportSuiteControllerBase(reader, orgContextResolver, hostScopeResolver)
{
    [HttpGet("revenue")]
    [ProducesResponseType(typeof(ReportRevenueDto), StatusCodes.Status200OK)]
    public Task<IActionResult> Revenue([FromQuery] ReportSuiteRequest request, CancellationToken cancellationToken) =>
        ViewAsync(
            request,
            async context => new ReportRevenueDto(ReportSuiteFrameDto.Of(context), await reports.GetAsync(context, cancellationToken)),
            cancellationToken);
}

using Casazen.Core.Authorization;
using Casazen.Core.Dashboard.Contracts;
using Casazen.Web.Authorization;
using Casazen.Web.Dashboard.DTOs;
using Casazen.Web.Dashboard.Support;
using Casazen.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Casazen.Web.Dashboard.Controllers;

[Authorize(Policy = CasazenPolicies.BookingRead)]
public sealed class ReportSuiteOccupancyController(
    IReportOccupancyService reports,
    IReportSuiteReader reader,
    IOrgContextResolver orgContextResolver,
    IHostScopeResolver hostScopeResolver) : ReportSuiteControllerBase(reader, orgContextResolver, hostScopeResolver)
{
    [HttpGet("occupancy")]
    [ProducesResponseType(typeof(ReportOccupancyDto), StatusCodes.Status200OK)]
    public Task<IActionResult> Occupancy([FromQuery] ReportSuiteRequest request, CancellationToken cancellationToken) =>
        ViewAsync(
            request,
            async context => new ReportOccupancyDto(ReportSuiteFrameDto.Of(context), await reports.GetAsync(context, cancellationToken)),
            cancellationToken);
}

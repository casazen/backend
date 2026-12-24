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
public sealed class ReportSuiteChannelsController(
    IReportChannelsService reports,
    IReportSuiteReader reader,
    IOrgContextResolver orgContextResolver,
    IHostScopeResolver hostScopeResolver) : ReportSuiteControllerBase(reader, orgContextResolver, hostScopeResolver)
{
    [HttpGet("channels")]
    [ProducesResponseType(typeof(ReportChannelsDto), StatusCodes.Status200OK)]
    public Task<IActionResult> Channels([FromQuery] ReportSuiteRequest request, CancellationToken cancellationToken) =>
        ViewAsync(
            request,
            async context => new ReportChannelsDto(ReportSuiteFrameDto.Of(context), await reports.GetAsync(context, cancellationToken)),
            cancellationToken);
}

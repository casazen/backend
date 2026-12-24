using Casazen.Core.Authorization;
using Casazen.Core.Dashboard.Contracts;
using Casazen.Core.Services;
using Casazen.Web.Authorization;
using Casazen.Web.Dashboard.DTOs;
using Casazen.Web.Dashboard.Support;
using Casazen.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Casazen.Web.Dashboard.Controllers;

public sealed class ReportSuiteMoneyController(
    IReportSuiteReader reader,
    IOrgContextResolver orgContextResolver,
    IHostScopeResolver hostScopeResolver,
    IAuthorizationService authorization,
    IReportMarginsService margins,
    IReportCollectionsService collections,
    IReportOwnersService owners) : ReportSuiteControllerBase(reader, orgContextResolver, hostScopeResolver)
{
    [HttpGet("margins")]
    [Authorize(Policy = CasazenPolicies.PaymentRead)]
    [ProducesResponseType(typeof(ReportMarginsDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Margins([FromQuery] ReportSuiteRequest request, CancellationToken cancellationToken)
    {
        // What the owners are owed keeps the permission it has in the statements, also when it is only a column of another report.
        var ownersHidden = !(await authorization.AuthorizeAsync(User, CasazenPolicies.AgencyStatementView)).Succeeded;
        return await ViewAsync(
            request,
            async context => new ReportMarginsDto(ReportSuiteFrameDto.Of(context), await margins.GetAsync(context, ownersHidden, cancellationToken)),
            cancellationToken);
    }

    [HttpGet("collections")]
    [Authorize(Policy = CasazenPolicies.PaymentRead)]
    [ProducesResponseType(typeof(ReportCollectionsDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public Task<IActionResult> Collections([FromQuery] ReportSuiteRequest request, CancellationToken cancellationToken) =>
        ViewAsync(
            request,
            async context => new ReportCollectionsDto(ReportSuiteFrameDto.Of(context), await collections.GetAsync(context, cancellationToken)),
            cancellationToken);

    [HttpGet("owners")]
    [Authorize(Policy = CasazenPolicies.PaymentRead)]
    [Authorize(Policy = CasazenPolicies.AgencyStatementView)]
    [ProducesResponseType(typeof(ReportOwnersDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public Task<IActionResult> Owners([FromQuery] ReportSuiteRequest request, CancellationToken cancellationToken) =>
        ViewAsync(
            request,
            async context => new ReportOwnersDto(ReportSuiteFrameDto.Of(context), await owners.GetAsync(context, cancellationToken)),
            cancellationToken);
}

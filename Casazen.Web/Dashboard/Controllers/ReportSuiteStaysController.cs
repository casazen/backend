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

public sealed class ReportSuiteStaysController(
    IReportSuiteReader reader,
    IOrgContextResolver orgContextResolver,
    IHostScopeResolver hostScopeResolver,
    IAuthorizationService authorization,
    IReportGuestsService guests,
    IReportOperationsService operations) : ReportSuiteControllerBase(reader, orgContextResolver, hostScopeResolver)
{
    [HttpGet("guests")]
    [Authorize(Policy = CasazenPolicies.GuestRead)]
    [ProducesResponseType(typeof(ReportGuestsDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Guests([FromQuery] ReportSuiteRequest request, CancellationToken cancellationToken)
    {
        var amountsHidden = await AmountsHiddenAsync();
        return await ViewAsync(
            request,
            async context => new ReportGuestsDto(ReportSuiteFrameDto.Of(context), await guests.GetAsync(context, amountsHidden, cancellationToken)),
            cancellationToken);
    }

    [HttpGet("operations")]
    [Authorize(Policy = CasazenPolicies.PropertyRead)]
    [ProducesResponseType(typeof(ReportOperationsDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Operations([FromQuery] ReportSuiteRequest request, CancellationToken cancellationToken)
    {
        var amountsHidden = await AmountsHiddenAsync();
        return await ViewAsync(
            request,
            async context => new ReportOperationsDto(ReportSuiteFrameDto.Of(context), await operations.GetAsync(context, amountsHidden, cancellationToken)),
            cancellationToken);
    }

    private async Task<bool> AmountsHiddenAsync() => !(await authorization.AuthorizeAsync(User, CasazenPolicies.PaymentRead)).Succeeded;
}

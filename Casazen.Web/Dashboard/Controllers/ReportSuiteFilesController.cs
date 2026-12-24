using Casazen.Core.Authorization;
using Casazen.Core.Dashboard.Contracts;
using Casazen.Core.Services;
using Casazen.Infrastructure.Dashboard.Reports;
using Casazen.Infrastructure.Services;
using Casazen.Web.Authorization;
using Casazen.Web.Dashboard.DTOs;
using Casazen.Web.Dashboard.Support;
using Casazen.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Casazen.Web.Dashboard.Controllers;

[Authorize(Policy = CasazenPolicies.PaymentRead)]
public sealed class ReportSuiteFilesController(
    IReportSuiteReader reader,
    IOrgContextResolver orgContextResolver,
    IHostScopeResolver hostScopeResolver,
    IAuthorizationService authorization,
    IReportFilesService files,
    IReportMarginsService margins) : ReportSuiteControllerBase(reader, orgContextResolver, hostScopeResolver)
{
    [HttpGet("files")]
    [ProducesResponseType(typeof(ReportFilesDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public Task<IActionResult> Files([FromQuery] ReportSuiteRequest request, CancellationToken cancellationToken) =>
        ViewAsync(
            request,
            async context => new ReportFilesDto(ReportSuiteFrameDto.Of(context), await files.GetAsync(context, cancellationToken)),
            cancellationToken);

    [HttpGet("files/margins")]
    [ProducesResponseType(typeof(FileContentResult), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> MarginsFile([FromQuery] ReportSuiteRequest request, [FromQuery] string? format, CancellationToken cancellationToken)
    {
        if (this.CheckFormat(string.IsNullOrWhiteSpace(format) ? "csv" : format, out var fileFormat) is { } formatProblem)
            return formatProblem;

        var ownersHidden = !(await authorization.AuthorizeAsync(User, CasazenPolicies.AgencyStatementView)).Succeeded;
        return await AnswerAsync(
            request,
            async context =>
            {
                var view = await margins.GetAsync(context, ownersHidden, cancellationToken);
                return this.ReportFile(
                    fileFormat == ReportFormat.Xlsx ? ReportFormat.Xlsx : ReportFormat.Csv,
                    fileFormat == ReportFormat.Xlsx ? ReportMarginsDocuments.Xlsx(context, view) : ReportMarginsDocuments.Csv(context, view),
                    HostReportDocuments.FileName(
                        "margine-per-casa", context.Period, ReportRequestChecks.FileExtensionOf(fileFormat == ReportFormat.Xlsx ? ReportFormat.Xlsx : ReportFormat.Csv)));
            },
            cancellationToken);
    }
}

using Casazen.Core.Dashboard.Contracts;
using Casazen.Core.Features;
using Casazen.Core.Services;
using Casazen.Web.Authorization;
using Casazen.Web.Dashboard.DTOs;
using Casazen.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Casazen.Web.Dashboard.Controllers;

[ApiController]
[Route("api/reports/suite/email")]
[FeatureGate(FeatureFlags.ReportsSuite)]
[Authorize(Policy = CasazenPolicies.PaymentRead)]
public sealed class ReportEmailController(IReportEmailService reportEmails, IOrgContextResolver orgContextResolver) : ControllerBase
{
    public const string RecipientNotAllowedCode = "report_email_not_allowed";

    [HttpGet]
    [ProducesResponseType(typeof(ReportEmailSettingsDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public Task<IActionResult> Get(CancellationToken cancellationToken) =>
        ForCallerAsync(async (orgId, userId) => Ok(ReportEmailSettingsDto.Of(await reportEmails.GetAsync(orgId, userId, cancellationToken))), cancellationToken);

    [HttpPut]
    [ProducesResponseType(typeof(ReportEmailSettingsDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public Task<IActionResult> Enable([FromBody] EnableReportEmailRequest request, CancellationToken cancellationToken) =>
        ForCallerAsync(
            async (orgId, userId) =>
            {
                var saved = await reportEmails.EnableAsync(
                    orgId, userId, new ReportEmailChange(request.RecipientUserId, request.Frequency, request.Parts), cancellationToken);
                return saved is null
                    ? this.ApiProblem(StatusCodes.Status422UnprocessableEntity, RecipientNotAllowedCode, "ReportEmailNotAllowed")
                    : Ok(ReportEmailSettingsDto.Of(saved));
            },
            cancellationToken);

    [HttpDelete]
    [ProducesResponseType(typeof(ReportEmailSettingsDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public Task<IActionResult> Disable(CancellationToken cancellationToken) =>
        ForCallerAsync(async (orgId, userId) => Ok(ReportEmailSettingsDto.Of(await reportEmails.DisableAsync(orgId, userId, cancellationToken))), cancellationToken);

    private async Task<IActionResult> ForCallerAsync(Func<Guid, string, Task<IActionResult>> answer, CancellationToken cancellationToken)
    {
        var orgId = await orgContextResolver.GetOrProvisionOrgIdAsync(cancellationToken);
        return orgId is { } org && User.GetUserId() is { Length: > 0 } userId
            ? await answer(org, userId)
            : this.ApiProblem(StatusCodes.Status403Forbidden, ProblemCodes.Forbidden, "Forbidden");
    }
}

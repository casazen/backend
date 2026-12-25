using System.Globalization;
using Casazen.Core.Authorization;
using Casazen.Core.Features;
using Casazen.Core.Multitenancy;
using Casazen.Core.Regulatory.Contracts;
using Casazen.Web.Agents.Support;
using Casazen.Web.Authorization;
using Casazen.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Casazen.Web.Agents.Controllers;

/// <summary>The numbers of the stays of a closed month, for who sends the ISTAT report by hand. They are read when the file is opened, for the houses of who opens it.</summary>
[ApiController]
[Route("api/agents/reports/istat-month")]
[Authorize(Policy = CasazenPolicies.PropertyWrite)]
[Authorize(Policy = CasazenPolicies.GuestRead)]
[FeatureGate(FeatureFlags.AgentEngine)]
[PrivateAnswer]
public sealed class IstatMonthReportController(
    IIstatMonthReport reports, IIstatMonths months, IOrgContextResolver orgContextResolver, IHostScopeResolver hostScopeResolver, ITenantContext tenant) : AgentControllerBase(tenant)
{
    [HttpGet]
    [RecordsExport("istat-month")]
    [ProducesResponseType(typeof(FileContentResult), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> Get([FromQuery] string? from, [FromQuery] string? to, [FromQuery] string? format, CancellationToken ct)
    {
        if (await HostCallerResolver.CallerAsync(User, orgContextResolver, hostScopeResolver, ct) is not { } caller)
            return Forbid();
        if (this.CheckFormat(format, out var kind) is { } wrong)
            return wrong;
        // One month at a time, and only when it is over: before that its numbers are not the ones to send.
        if (from != to || !DateOnly.TryParseExact($"{from}-01", "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var month) || month > months.LastMonth)
            return this.ApiProblem(StatusCodes.Status400BadRequest, ReportRequestChecks.InvalidPeriodCode, "ReportInvalidPeriod");

        var file = await reports.BuildAsync(caller.Scope, month, kind == ReportFormat.Xlsx, CultureInfo.CurrentUICulture.TwoLetterISOLanguageName, ct);
        return File(file.Content, file.ContentType, file.FileName);
    }
}

using Casazen.Core.Authorization;
using Casazen.Core.Dashboard.Contracts;
using Casazen.Core.Dashboard.Reports;
using Casazen.Core.Features;
using Casazen.Core.Services;
using Casazen.Web.Authorization;
using Casazen.Web.Dashboard.Support;
using Casazen.Web.Infrastructure;
using Microsoft.AspNetCore.Mvc;

namespace Casazen.Web.Dashboard.Controllers;

[ApiController]
[Route("api/reports/suite")]
[FeatureGate(FeatureFlags.ReportsSuite)]
public abstract class ReportSuiteControllerBase(
    IReportSuiteReader reader,
    IOrgContextResolver orgContextResolver,
    IHostScopeResolver hostScopeResolver) : ControllerBase
{
    private const string InvalidPropertiesCode = "report_invalid_properties";

    private const int MaxProperties = 200;

    /// <summary>Checks the filters, resolves what the caller reaches and answers with <paramref name="view"/>, or with the problem of the request.</summary>
    protected Task<IActionResult> ViewAsync<T>(
        ReportSuiteRequest request, Func<ReportSuiteContext, Task<T>> view, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(view);
        return AnswerAsync(request, async context => Ok(await view(context)), cancellationToken);
    }

    protected async Task<IActionResult> AnswerAsync(
        ReportSuiteRequest request, Func<ReportSuiteContext, Task<IActionResult>> answer, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(answer);

        if (this.CheckPeriod(request.From, request.To, out var first, out var last) is { } periodProblem)
            return periodProblem;
        if (this.CheckCurrency(request.Currency, out var currency) is { } currencyProblem)
            return currencyProblem;
        if (ComparisonOf(request.Compare) is not { } compare)
            return this.ApiProblem(StatusCodes.Status400BadRequest, ReportRequestChecks.InvalidCompareCode, "ReportSuiteInvalidCompare");
        var properties = request.PropertyId ?? [];
        if (properties.Length > MaxProperties || properties.Contains(Guid.Empty))
            return this.ApiProblem(StatusCodes.Status400BadRequest, InvalidPropertiesCode, "ReportSuiteInvalidProperties", MaxProperties);

        var orgId = await orgContextResolver.GetOrProvisionOrgIdAsync(cancellationToken);
        if (orgId is null || await hostScopeResolver.ResolveHostScopeAsync(User, orgId.Value, cancellationToken) is not { } scope)
            return this.ApiProblem(StatusCodes.Status403Forbidden, ProblemCodes.Forbidden, "Forbidden");

        var context = await reader.OpenAsync(scope, new ReportSuiteQuery(first, last, compare, properties, currency), cancellationToken);
        Response.Headers.CacheControl = "no-store";
        return await answer(context);
    }

    private static ReportComparison? ComparisonOf(string? word) => word?.Trim().ToLowerInvariant() switch
    {
        null or "" or "year" => ReportComparison.Year,
        "previous" => ReportComparison.Previous,
        "none" => ReportComparison.None,
        _ => null,
    };
}

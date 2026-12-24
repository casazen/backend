using System.Globalization;
using Casazen.Core.Authorization;
using Casazen.Core.Dashboard.Contracts;
using Casazen.Core.Features;
using Casazen.Core.Services;
using Casazen.Core.Validation;
using Casazen.Web.Authorization;
using Casazen.Web.Dashboard.DTOs;
using Casazen.Web.DTOs;
using Casazen.Web.Infrastructure;
using Casazen.Web.Resources;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;

namespace Casazen.Web.Controllers;

/// <summary>
/// Host dashboard (PC-16, A2-29): KPIs computed on the server for a period, the host's day (SR-03) and the state of the iCal
/// import feeds. Every read is limited to the caller's org and, unless the role is org-wide, to the properties they reach
/// (<see cref="Casazen.Core.Authorization.HostScope"/>, TN-3), filtered in SQL.
/// </summary>
[ApiController]
[Route("api/dashboard")]
[Authorize(Policy = CasazenPolicies.BookingRead)]
public class DashboardController(
    IHostDashboardService dashboardService,
    IHostTodayService todayService,
    IOrgContextResolver orgContextResolver,
    IHostScopeResolver hostScopeResolver,
    IAuthorizationService authorizationService,
    IFeatureFlags? features = null) : ControllerBase
{
    public const string InvalidPeriodCode = "dashboard_invalid_period";

    public const string InvalidCurrencyCode = "dashboard_invalid_currency";

    private const int MinYear = 2000;
    private const int MaxYear = 2100;

    private static readonly TimeSpan IcalRetryWindow = TimeSpan.FromHours(2);

    /// <summary>
    /// KPIs of the period: occupancy (occupied / available nights), revenue, today's arrivals and departures (Europe/Rome),
    /// upcoming check-ins and the last bookings. <c>period=Month</c> (default) with an optional <c>month=yyyy-MM</c> (the
    /// current month when missing), <c>period=Last30Days</c> (today included) or <c>period=Next30Days</c> (today included).
    /// 400 <c>dashboard_invalid_period</c>. SR-03, all optional: <c>propertyId</c> narrows everything to one property of the
    /// caller's reach (404 for any other), <c>compare=true</c> adds the figures of the period before (<c>previous</c>), and the
    /// money collected (<c>collected</c>) is there only for a caller who may read payments. The money is of the properties of one
    /// currency, never two added up: <c>currency</c> (<c>EUR</c>, <c>CHF</c>; 400 <c>dashboard_invalid_currency</c>) when the scope has
    /// properties in it, otherwise the currency of most of them; the answer says its <c>currency</c> and the <c>currencies</c> of the scope.
    /// </summary>
    [HttpGet("kpis")]
    [ProducesResponseType(typeof(HostDashboardKpisDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<HostDashboardKpisDto>> GetKpis(
        [FromQuery] string? period,
        [FromQuery] string? month,
        [FromQuery] Guid? propertyId,
        [FromQuery] bool compare,
        [FromQuery] string? currency,
        CancellationToken cancellationToken)
    {
        if (!TryParsePeriod(period, month, out var kind, out var monthStart))
            return this.ApiProblem(StatusCodes.Status400BadRequest, InvalidPeriodCode, "DashboardInvalidPeriod");
        if (!ReportCurrencyRules.TryParse(currency, out var asked))
            return this.ApiProblem(StatusCodes.Status400BadRequest, InvalidCurrencyCode, "ReportInvalidCurrency");

        var scope = await GetScopeAsync(cancellationToken);
        if (scope is null)
            return this.ApiProblem(StatusCodes.Status403Forbidden, ProblemCodes.Forbidden, "Forbidden");

        var query = new HostDashboardQuery(kind, monthStart, propertyId, compare, await CanReadPaymentsAsync(), Currency: asked);
        var kpis = await dashboardService.GetKpisAsync(scope, query, cancellationToken);
        return Ok(HostDashboardKpisDto.From(kpis));
    }

    /// <summary>
    /// The numbers of the Home in one read (SR-03b): the figures of <c>kpis</c> (same code) for the period and for the one before,
    /// the difference between them worked out here (<c>occupancy.deltaPoints</c> in percentage points, <c>revenue.deltaPercent</c>),
    /// the stays that arrive in the period and in the one before with the requests waiting for the host (<c>upcoming</c>), the next
    /// three arrivals from today (<c>nextArrivals</c>) and the revenue by ISO week or by month, which adds up to the revenue
    /// (<c>series</c>). <c>period=Month</c> (default, with an optional <c>month=yyyy-MM</c>), <c>Last30Days</c>, <c>Next30Days</c> or
    /// <c>Custom</c> with <c>from</c> and <c>to</c> (<c>yyyy-MM-dd</c>, both included, at most 366 days); 400
    /// <c>dashboard_invalid_period</c>. <c>propertyId</c> narrows everything to one property of the caller's reach (404 for any other).
    /// Money is payment data (SR-D7): without <c>payment.read</c> the answer has no <c>revenue</c>, <c>collected</c> or <c>series</c>
    /// (nor the same inside <c>previous</c>) at all. The money follows the currency rule of <c>kpis</c> (<c>currency</c>, <c>currencies</c>).
    /// </summary>
    [HttpGet("overview")]
    [ProducesResponseType(typeof(HostOverviewDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<HostOverviewDto>> GetOverview(
        [FromQuery] string? period,
        [FromQuery] string? month,
        [FromQuery(Name = "from")] DateOnly? fromDay,
        [FromQuery(Name = "to")] DateOnly? toDay,
        [FromQuery] Guid? propertyId,
        [FromQuery] string? currency,
        CancellationToken cancellationToken)
    {
        if (!TryParseOverviewPeriod(period, month, fromDay, toDay, out var kind, out var monthStart))
            return this.ApiProblem(StatusCodes.Status400BadRequest, InvalidPeriodCode, "DashboardInvalidOverviewPeriod");
        if (!ReportCurrencyRules.TryParse(currency, out var asked))
            return this.ApiProblem(StatusCodes.Status400BadRequest, InvalidCurrencyCode, "ReportInvalidCurrency");

        var scope = await GetScopeAsync(cancellationToken);
        if (scope is null)
            return this.ApiProblem(StatusCodes.Status403Forbidden, ProblemCodes.Forbidden, "Forbidden");

        var readsPayments = await CanReadPaymentsAsync();
        var query = new HostOverviewQuery(kind, monthStart, fromDay, toDay, propertyId, readsPayments, asked);
        var overview = await dashboardService.GetOverviewAsync(scope, query, cancellationToken);
        var money = readsPayments && features?.IsEnabled(FeatureFlags.DashboardQueues) == true
            ? await dashboardService.GetMoneyAsync(scope, query, cancellationToken)
            : null;
        return Ok(HostOverviewDto.From(overview, money));
    }

    /// <summary>
    /// The host's day in one read (SR-03): today's arrivals and departures (Europe/Rome) with how far their online check-in is, the
    /// check-ins to come, the "pay at the property" requests waiting with the time left to answer, and the things to do, most
    /// pressing first, each with what it lacks and where it leads (a key, never a path). The stays whose payment failed are
    /// listed only for a caller who may read payments.
    /// </summary>
    [HttpGet("today")]
    [ProducesResponseType(typeof(HostTodayDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<HostTodayDto>> GetToday(CancellationToken cancellationToken)
    {
        var scope = await GetScopeAsync(cancellationToken);
        if (scope is null)
            return this.ApiProblem(StatusCodes.Status403Forbidden, ProblemCodes.Forbidden, "Forbidden");

        var today = await todayService.GetTodayAsync(
            scope,
            new HostTodayOptions(await CanReadPaymentsAsync(), features?.IsEnabled(FeatureFlags.DashboardQueues) == true),
            cancellationToken);
        return Ok(HostTodayDto.From(today));
    }

    [HttpGet("work-log")]
    [FeatureGate(FeatureFlags.DashboardTodayCards)]
    [ProducesResponseType(typeof(WorkLogSummaryDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<WorkLogSummaryDto>> GetWorkLog([FromServices] IWorkLogService workLog, CancellationToken cancellationToken)
    {
        var scope = await GetScopeAsync(cancellationToken);
        if (scope is null)
            return this.ApiProblem(StatusCodes.Status403Forbidden, ProblemCodes.Forbidden, "Forbidden");

        return Ok(WorkLogSummaryDto.From(await workLog.SummaryAsync(scope, cancellationToken)));
    }

    [HttpGet("ical-feeds")]
    [Authorize(Policy = CasazenPolicies.PropertyRead)]
    [ProducesResponseType(typeof(IReadOnlyList<HostDashboardIcalFeedDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<IReadOnlyList<HostDashboardIcalFeedDto>>> GetIcalFeeds(
        [FromServices] IStringLocalizer<SharedResources> localizer,
        CancellationToken cancellationToken)
    {
        var scope = await GetScopeAsync(cancellationToken);
        if (scope is null)
            return this.ApiProblem(StatusCodes.Status403Forbidden, ProblemCodes.Forbidden, "Forbidden");

        var feeds = await dashboardService.GetIcalFeedsAsync(scope, cancellationToken);
        var now = DateTime.UtcNow;
        return Ok(feeds.Select(feed =>
        {
            var (code, message) = ICalErrorMessages.Describe(feed.LastError, localizer);
            return new HostDashboardIcalFeedDto
            {
                FeedId = feed.FeedId,
                PropertyId = feed.PropertyId,
                PropertyName = feed.PropertyName,
                Channel = feed.Channel.ToString(),
                Label = feed.Label,
                LastImportAt = feed.LastImportAt,
                LastImportStatus = feed.LastImportStatus?.ToString(),
                LastErrorCode = code,
                LastError = message,
                Deprecated = feed.Deprecated,
                RetryingAutomatically = features?.IsEnabled(FeatureFlags.HostTaskAutomation) == true
                    && feed.FailingSince is { } since && now - since < IcalRetryWindow,
            };
        }).ToList());
    }

    private async Task<Casazen.Core.Authorization.HostScope?> GetScopeAsync(CancellationToken cancellationToken)
    {
        var orgId = await orgContextResolver.GetOrProvisionOrgIdAsync(cancellationToken);
        return orgId is null ? null : await hostScopeResolver.ResolveHostScopeAsync(User, orgId.Value, cancellationToken);
    }

    private async Task<bool> CanReadPaymentsAsync() =>
        (await authorizationService.AuthorizeAsync(User, CasazenPolicies.PaymentRead)).Succeeded;

    public static bool TryParsePeriod(string? period, string? month, out HostDashboardPeriodKind kind, out DateOnly? monthStart)
    {
        monthStart = null;

        return TryParseKind(period, out kind) && kind != HostDashboardPeriodKind.Custom && TryParseMonth(kind, month, out monthStart);
    }

    public static bool TryParseOverviewPeriod(
        string? period,
        string? month,
        DateOnly? from,
        DateOnly? to,
        out HostDashboardPeriodKind kind,
        out DateOnly? monthStart)
    {
        monthStart = null;
        if (!TryParseKind(period, out kind))
            return false;

        if (kind == HostDashboardPeriodKind.Custom)
        {
            return string.IsNullOrWhiteSpace(month)
                && from is { } first
                && to is { } last
                && HostDashboardPeriod.TryCustom(first, last, out _);
        }

        return from is null && to is null && TryParseMonth(kind, month, out monthStart);
    }

    private static bool TryParseKind(string? period, out HostDashboardPeriodKind kind)
    {
        kind = HostDashboardPeriodKind.Month;
        if (string.IsNullOrWhiteSpace(period))
            return true;

        return EnumNames.TryParseDefined(period, out kind);
    }

    private static bool TryParseMonth(HostDashboardPeriodKind kind, string? month, out DateOnly? monthStart)
    {
        monthStart = null;
        if (string.IsNullOrWhiteSpace(month))
            return true;

        if (kind != HostDashboardPeriodKind.Month
            || !DateOnly.TryParseExact(month.Trim(), "yyyy-MM", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)
            || parsed.Year is < MinYear or > MaxYear)
            return false;

        monthStart = parsed;
        return true;
    }
}

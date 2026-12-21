using Casazen.Infrastructure.Services;
using Casazen.Infrastructure.SiteProfile.Services.SearchConsole;
using Casazen.Web.Authorization;
using Casazen.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace Casazen.Web.SiteProfile.Controllers;

[ApiController]
public sealed class SeoActionsController(SeoActions actions) : ControllerBase
{
    [HttpPost("api/public/seo/actions")]
    [AllowAnonymous]
    [EnableRateLimiting(RateLimitPolicies.PublicSeoEvents)]
    [RequestSizeLimit(1024)]
    public async Task<IActionResult> Record([FromBody] SeoAction action, CancellationToken ct) =>
        await actions.RecordAsync(action, ct) ? NoContent() : BadRequest();

    [HttpGet("api/admin/seo/review-schedule")]
    [Authorize(Policy = CasazenPolicies.AdminOnly)]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> Schedule([FromServices] SeoReviewSchedule schedule, CancellationToken ct) =>
        Ok(await schedule.ReadAsync(ct));

    [HttpGet("api/admin/seo/bing")]
    [Authorize(Policy = CasazenPolicies.AdminOnly)]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> Bing([FromServices] BingDiscovery bing, CancellationToken ct) =>
        Ok(await bing.ReportAsync(ct));

    [HttpGet("api/admin/seo/actions")]
    [Authorize(Policy = CasazenPolicies.AdminOnly)]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> Report(CancellationToken ct, [FromQuery] int days = 28) =>
        Ok(await actions.ReportAsync(days, ct));
}

using Casazen.Core.Authorization;
using Casazen.Core.Features;
using Casazen.Infrastructure.Services;
using Casazen.Web.Authorization;
using Casazen.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace Casazen.Web.Controllers;

[ApiController]
[Route("api/campaigns/studio/library")]
[FeatureGate(FeatureFlags.CrmMarketing)]
[FeatureGate(FeatureFlags.MarketingContentStudio)]
[FeatureGate(FeatureFlags.MarketingMediaLibrary)]
[Authorize(Policy = CasazenPolicies.Marketing)]
public sealed class MarketingMediaController(MarketingMediaLibrary library, IOrgContextResolver orgs, IHostScopeResolver scopes) : ControllerBase
{
    public sealed class UploadForm
    {
        public IFormFile? File { get; set; }
        public string? Kind { get; set; }
        public Guid? PropertyId { get; set; }
        public string? Title { get; set; }
    }

    public sealed record PlaceImport(string? Title, Guid? PropertyId);

    private async Task<IActionResult> WithinScope(Func<HostScope, Task<IActionResult>> action)
    {
        var ct = HttpContext.RequestAborted;
        var org = await orgs.GetOrProvisionOrgIdAsync(ct);
        if (org is null) return Unauthorized();
        var scope = await scopes.ResolveHostScopeAsync(User, org.Value, ct);
        return scope is null ? Forbid() : await action(scope);
    }

    [HttpGet]
    public Task<IActionResult> List(CancellationToken ct) => WithinScope(async scope => Ok(await library.ListAsync(scope, ct)));

    [HttpPost]
    [Consumes("multipart/form-data")]
    [EnableRateLimiting(RateLimitPolicies.MarketingMediaLibrary)]
    [RequestSizeLimit(MarketingMediaLimits.MaxRequestBytes)]
    [RequestFormLimits(MultipartBodyLengthLimit = MarketingMediaLimits.MaxRequestBytes)]
    public Task<IActionResult> Upload([FromForm] UploadForm form, CancellationToken ct) => WithinScope(async scope =>
    {
        if (form.File is null || form.File.Length == 0)
            throw new Casazen.Core.Exceptions.DomainRuleException("marketing_media_file_invalid", "marketing_media_file_invalid");
        if (form.File.Length > MarketingMediaLimits.MaxBytes)
            throw new Casazen.Core.Exceptions.DomainRuleException("marketing_media_too_large", "marketing_media_too_large");
        var bytes = new byte[form.File.Length];
        await using (var input = form.File.OpenReadStream())
            await input.ReadExactlyAsync(bytes, ct);
        return Ok(await library.UploadAsync(scope, form.Kind, bytes, form.PropertyId, form.Title, User.GetUserId(), ct));
    });

    [HttpDelete("{id:guid}")]
    public Task<IActionResult> Delete(Guid id, CancellationToken ct) => WithinScope(async scope =>
    {
        await library.DeleteAsync(scope, id, ct);
        return NoContent();
    });

    [HttpGet("image")]
    [EnableRateLimiting(RateLimitPolicies.MarketingMediaLibrary)]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public Task<IActionResult> Image([FromQuery] string? url, CancellationToken ct) => WithinScope(async scope =>
    {
        var (content, type) = await library.ImageAsync(scope, url, ct);
        return File(content, type);
    });

    [HttpGet("places")]
    [EnableRateLimiting(RateLimitPolicies.MarketingMediaLibrary)]
    public Task<IActionResult> Places([FromQuery] string? q, CancellationToken ct) =>
        WithinScope(async _ => Ok(await library.SearchPlacesAsync(q, ct)));

    [HttpPost("places")]
    [EnableRateLimiting(RateLimitPolicies.MarketingMediaLibrary)]
    public Task<IActionResult> ImportPlace(PlaceImport request, CancellationToken ct) =>
        WithinScope(async scope => Ok(await library.ImportPlaceAsync(scope, request.Title, request.PropertyId, User.GetUserId(), ct)));
}

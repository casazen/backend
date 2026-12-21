using Casazen.Infrastructure.GuestPortal;
using Casazen.Core.Features;
using Casazen.Core.GuestPortal;
using Casazen.Infrastructure.Data;
using Casazen.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Web.Controllers;

[ApiController]
[Route("api/public/welcome/{token}/guide")]
[AllowAnonymous]
[FeatureGate(FeatureFlags.GuestPortal)]
[EnableRateLimiting(RateLimitPolicies.PublicMarketingConsent)]
[PrivateAnswer]
public sealed class PublicGuestHouseGuideController(AppDbContext db, GuestHouseGuideStorage guides, GuestGuideFiles files, IFeatureFlags flags) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> Get(string token, CancellationToken ct, [FromQuery] string? language = null)
    {
        var property = await WelcomePropertyAsync(token, ct);
        if (property is null)
            return NotFound();
        var guide = VisibleGuide(property);
        return Ok(new { guide = guide.ForLanguage(language), property.HouseRules, orgSlug = property.Slug });
    }

    [HttpGet("media/{id:guid}")]
    [FeatureGate(FeatureFlags.GuestGuideMedia)]
    public async Task<IActionResult> Media(string token, Guid id, CancellationToken ct)
    {
        var property = await WelcomePropertyAsync(token, ct);
        return property is null ? NotFound() : await files.ReadAsync(property.Id, VisibleGuide(property), id, ct);
    }

    private GuestHouseGuide VisibleGuide(WelcomeProperty property)
    {
        var guide = guides.Read(property.Id, property.Json).ForVisitor(false);
        return flags.IsEnabled(FeatureFlags.GuestGuideMedia) ? guide : guide with { Content = null };
    }

    private sealed record WelcomeProperty(Guid Id, string? Json, string HouseRules, string? Slug);

    private async Task<WelcomeProperty?> WelcomePropertyAsync(string token, CancellationToken ct)
    {
        if (!GuestPortalRules.IsWellFormedToken(token))
            return null;

        return await (
            from link in db.PropertyWelcomeLinks.IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
            join home in db.Properties.IgnoreQueryFilters([AppDbContext.TenantQueryFilter]) on link.PropertyId equals home.Id
            where link.Token == token && link.RevokedAt == null && home.OrgId == link.OrgId && home.Org.IsActive && home.IsActive
            select new WelcomeProperty(home.Id, home.GuestHouseGuideJson, home.HouseRules, home.Org.Slug))
            .SingleOrDefaultAsync(ct);
    }
}

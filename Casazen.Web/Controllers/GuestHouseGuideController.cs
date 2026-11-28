using Casazen.Core.Features;
using Casazen.Core.GuestPortal;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Web.Authorization;
using Casazen.Web.BackgroundJobs;
using Casazen.Web.Infrastructure;
using Hangfire;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Casazen.Web.Controllers;

[ApiController]
[Route("api/properties/{propertyId:guid}/guest-house-guide")]
[Authorize(Policy = CasazenPolicies.GuestPortalManage)]
[FeatureGate(FeatureFlags.GuestPortal)]
[PrivateAnswer]
public sealed class GuestHouseGuideController(
    AppDbContext db, IHostResourceLookup resources, IAuthorizationService authorization, GuestHouseGuideStorage guides,
    IBackgroundJobClient jobs, ILogger<GuestHouseGuideController> logger) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> Get(Guid propertyId, CancellationToken ct)
    {
        var scope = await resources.ForPropertyAsync(propertyId, ct);
        if (scope is null || !await authorization.IsAuthorizedAsync(User, scope, PropertyOperations.Write))
            return NotFound();

        var json = await db.Properties.Where(p => p.Id == propertyId && p.OrgId == scope.OrgId)
            .Select(p => p.GuestHouseGuideJson).SingleAsync(ct);
        return Ok(guides.Read(propertyId, json) with { Translations = null });
    }

    [HttpPut]
    [RequestSizeLimit(65_536)]
    public async Task<IActionResult> Put(Guid propertyId, GuestHouseGuide guide, CancellationToken ct)
    {
        var scope = await resources.ForPropertyAsync(propertyId, ct);
        if (scope is null || !await authorization.IsAuthorizedAsync(User, scope, PropertyOperations.Write))
            return NotFound();

        var json = guides.Protect(propertyId, guide with { Translations = null });
        var changed = await db.Properties.Where(p => p.Id == propertyId && p.OrgId == scope.OrgId)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.GuestHouseGuideJson, json), ct);
        if (changed != 1)
            return NotFound();

        QueueTranslation(scope.OrgId, propertyId);
        return NoContent();
    }

    private void QueueTranslation(Guid orgId, Guid propertyId)
    {
        try
        {
            jobs.Enqueue<GuestGuideTranslationJob>(job => job.ExecuteAsync(orgId, propertyId, CancellationToken.None));
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not queue the translation of the guest guide of property {PropertyId}", propertyId);
        }
    }
}

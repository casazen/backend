using System.ComponentModel.DataAnnotations;
using Casazen.Core.Features;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.GuestPortal;
using Casazen.Web.Authorization;
using Casazen.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Web.Controllers;

[ApiController]
[Route("api/ask/guide-drafts")]
[Authorize(Policy = CasazenPolicies.GuestPortalManage)]
[FeatureGate(FeatureFlags.AskActions)]
[FeatureGate(FeatureFlags.GuestPortal)]
[PrivateAnswer]
public sealed class AskGuideDraftsController(
    AppDbContext db, IHostResourceLookup resources, IAuthorizationService authorization, GuestGuideSectionDrafts drafts)
    : ControllerBase
{
    [HttpPost]
    [AiRateLimit]
    public async Task<IActionResult> Draft(AskGuideDraftRequest input, CancellationToken ct)
    {
        if (!GuestGuideSectionDrafts.IsSection(input.Section))
            return BadRequest();

        var scope = await resources.ForPropertyAsync(input.PropertyId, ct);
        if (scope is null || !await authorization.IsAuthorizedAsync(User, scope, PropertyOperations.Write))
            return NotFound();

        var property = await db.Properties.AsNoTracking()
            .Where(p => p.Id == input.PropertyId && p.OrgId == scope.OrgId)
            .Where(PropertyRentalModeRules.IsShortRent)
            .SingleOrDefaultAsync(ct);
        if (property is null)
            return NotFound();

        var draft = await drafts.DraftAsync(property, input.Section, input.Request, input.Attempt, ct);
        return draft is null ? NoContent() : Ok(draft);
    }
}

public sealed record AskGuideDraftRequest(
    Guid PropertyId,
    [Required, StringLength(20)] string Section,
    [StringLength(300)] string? Request = null,
    [Range(0, 20)] int Attempt = 0);

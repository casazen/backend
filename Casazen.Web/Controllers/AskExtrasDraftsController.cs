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
[Route("api/ask/extras-drafts")]
[Authorize(Policy = CasazenPolicies.GuestPortalManage)]
[FeatureGate(FeatureFlags.AskActions)]
[FeatureGate(FeatureFlags.GuestPortal)]
[PrivateAnswer]
public sealed class AskExtrasDraftsController(
    AppDbContext db, IHostResourceLookup resources, IAuthorizationService authorization, GuestExtrasDrafts drafts)
    : ControllerBase
{
    [HttpPost]
    [AiRateLimit]
    public async Task<IActionResult> Draft(AskExtrasDraftRequest input, CancellationToken ct)
    {
        var scope = await resources.ForPropertyAsync(input.PropertyId, ct);
        if (scope is null || !await authorization.IsAuthorizedAsync(User, scope, PropertyOperations.Write))
            return NotFound();

        var property = await db.Properties.AsNoTracking()
            .Where(p => p.Id == input.PropertyId && p.OrgId == scope.OrgId)
            .Where(PropertyRentalModeRules.IsShortRent)
            .SingleOrDefaultAsync(ct);
        if (property is null)
            return NotFound();

        var existing = await db.GuestHostExtras.AsNoTracking().Where(x => x.OrgId == scope.OrgId)
            .Select(x => x.Name).ToListAsync(ct);
        var draft = await drafts.DraftAsync(property, existing, input.Request, input.Attempt, ct);
        return draft.Extras.Count == 0 ? NoContent() : Ok(draft);
    }
}

public sealed record AskExtrasDraftRequest(
    Guid PropertyId,
    [StringLength(300)] string? Request = null,
    [Range(0, 20)] int Attempt = 0);

using System.ComponentModel.DataAnnotations;
using Casazen.Core.Features;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Services;
using Casazen.Web.Authorization;
using Casazen.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Web.Controllers;

[ApiController]
[Route("api/ask/property-drafts")]
[Authorize(Policy = CasazenPolicies.PropertyWrite)]
[FeatureGate(FeatureFlags.AskActions)]
[PrivateAnswer]
public sealed class AskPropertyDraftsController(
    AppDbContext db, IHostResourceLookup resources, IAuthorizationService authorization, PropertyTextDrafts drafts)
    : ControllerBase
{
    [HttpPost]
    [AiRateLimit]
    public async Task<IActionResult> Draft(AskPropertyDraftRequest input, CancellationToken ct)
    {
        if (!PropertyTextDrafts.IsKind(input.Kind))
            return BadRequest();

        var scope = await resources.ForPropertyAsync(input.PropertyId, ct);
        if (scope is null || !await authorization.IsAuthorizedAsync(User, scope, PropertyOperations.Write))
            return NotFound();

        var property = await db.Properties.AsNoTracking()
            .SingleOrDefaultAsync(p => p.Id == input.PropertyId && p.OrgId == scope.OrgId, ct);
        if (property is null)
            return NotFound();

        var draft = await drafts.DraftAsync(property, input.Kind, input.Request, input.Attempt, ct);
        return draft is null ? NoContent() : Ok(draft);
    }
}

public sealed record AskPropertyDraftRequest(
    Guid PropertyId,
    [Required, StringLength(20)] string Kind,
    [StringLength(300)] string? Request = null,
    [Range(0, 20)] int Attempt = 0);

using Casazen.Core.Features;
using Casazen.Core.Properties.Contracts;
using Casazen.Core.Properties.Services;
using Casazen.Web.Controllers;
using Casazen.Web.GuestPortal.DTOs;
using Casazen.Web.Infrastructure;
using Casazen.Web.Resources;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Localization;

namespace Casazen.Web.GuestPortal.Controllers;

[FeatureGate(FeatureFlags.PropertyAccessFields)]
public sealed class GuestPortalAccessFieldsController(IPropertyAccessFieldService fields, IStringLocalizer<SharedResources> t)
    : GuestPortalControllerBase
{
    private const string LegacyLabelKey = "AccessFieldLegacyLabel";

    [HttpGet("access-fields")]
    [ProducesResponseType(typeof(IReadOnlyList<GuestAccessFieldDto>), StatusCodes.Status200OK)]
    public async Task<IActionResult> List(CancellationToken ct)
    {
        var list = await fields.GuestListAsync(Portal.OrgId, Portal.BookingId, Portal.Language, ct);
        return Ok(list.Select(f => GuestAccessFieldDto.From(f, t[LegacyLabelKey].Value)).ToList());
    }

    [HttpPost("access-fields/{key}/reveal")]
    [EnableRateLimiting(RateLimitPolicies.GuestPortalWrite)]
    [ProducesResponseType(typeof(GuestAccessFieldRevealDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Reveal(string key, CancellationToken ct)
    {
        if (!PropertyAccessFieldRules.IsValidKey(key) && key != PropertyAccessFieldRules.LegacyAccessCodeKey)
            return this.ApiProblem(StatusCodes.Status404NotFound, PropertyAccessFieldErrors.NotFound, PropertyAccessFieldErrors.NotFoundMessageKey);
        var value = await fields.GuestRevealAsync(Portal.OrgId, Portal.BookingId, key, ct);
        return value is null
            ? this.ApiProblem(StatusCodes.Status403Forbidden, PropertyAccessFieldErrors.NotReleased, PropertyAccessFieldErrors.NotReleasedMessageKey)
            : Ok(new GuestAccessFieldRevealDto(value));
    }
}

using Casazen.Core.Authorization;
using Casazen.Core.Features;
using Casazen.Core.Operations.Contracts;
using Casazen.Core.Services;
using Casazen.Web.Authorization;
using Casazen.Web.Authorization.Support;
using Casazen.Web.Infrastructure;
using Casazen.Web.Operations.DTOs;
using Casazen.Web.Operations.Mapping;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Casazen.Web.Operations.Controllers;

[ApiController]
[Authorize(Policy = CasazenPolicies.BookingRead)]
[FeatureGate(FeatureFlags.StayJourney)]
[PrivateAnswer]
public sealed class StayJourneyController(
    IHostResourceLookup resources,
    IAuthorizationService authorization,
    IOrgContextResolver orgs,
    IStayJourneyService journeys,
    StayJourneyTexts texts) : ControllerBase
{
    [HttpGet("api/bookings/{id:guid}/stay-journey")]
    [ProducesResponseType(typeof(StayJourneyDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Get(Guid id, CancellationToken ct)
    {
        var check = await this.BookingAsync(resources, authorization, id, BookingOperations.Read, ct);
        if (check.Denied is not null) return check.Denied;
        var entry = await journeys.GetAsync(check.Resource!.OrgId, id, ct);
        if (entry is null)
            return this.ApiProblem(StatusCodes.Status404NotFound, "booking_not_found", "BookingNotFound");
        return Ok(StayJourneyDto.From(entry.Journey, entry.Journey.InSwitzerland, texts));
    }

    [HttpGet("api/settings/stay-journey")]
    [ProducesResponseType(typeof(StayJourneySettingsView), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetSettings(CancellationToken ct)
    {
        if (await orgs.GetOrProvisionOrgIdAsync(ct) is not { } orgId)
            return Forbid();
        return Ok(await journeys.GetSettingsAsync(orgId, ct));
    }

    [HttpPut("api/settings/stay-journey")]
    [Authorize(Policy = CasazenPolicies.OrgBillingAdmin)]
    [ProducesResponseType(typeof(StayJourneySettingsView), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> PutSettings([FromBody] StayJourneySettingsRequest request, CancellationToken ct)
    {
        if (await orgs.GetOrProvisionOrgIdAsync(ct) is not { } orgId || User.GetUserId() is not { } userId)
            return Forbid();
        var saved = await journeys.SaveSettingsAsync(
            orgId, new StayJourneySettingsCommand(request.BlockedThresholdHours, request.DisabledSteps ?? [], request.GuestReminders!), userId, ct);
        return Ok(saved);
    }
}

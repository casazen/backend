using Casazen.Core.Authorization;
using Casazen.Core.CheckIn.Contracts;
using Casazen.Core.CheckIn.Services;
using Casazen.Core.Features;
using Casazen.Core.Utilities;
using Casazen.Web.Authorization;
using Casazen.Web.CheckIn.DTOs;
using Casazen.Web.Infrastructure;
using Casazen.Web.Operations.Mapping;
using Casazen.Web.Resources;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;

namespace Casazen.Web.CheckIn.Controllers;

[ApiController]
[Route("api/checkin-queue")]
[Authorize(Policy = CasazenPolicies.BookingRead)]
[FeatureGate(FeatureFlags.StayJourney)]
[FeatureGate(FeatureFlags.CheckinQueue)]
[PrivateAnswer]
public sealed class CheckinQueueController(
    IOrgContextResolver orgs,
    IHostScopeResolver scopes,
    ICheckinQueueService queue,
    StayJourneyTexts texts,
    IStringLocalizer<SharedResources> t,
    TimeProvider clock) : ControllerBase
{
    [HttpGet]
    [ProducesResponseType(typeof(CheckinQueuePageDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> List(
        [FromQuery] CheckinQueueFilter? filter,
        [FromQuery] Guid? propertyId,
        [FromQuery] DateOnly? from,
        [FromQuery] DateOnly? to,
        [FromQuery] int? page,
        [FromQuery] int? pageSize,
        CancellationToken ct)
    {
        var start = from ?? clock.TodayInRomeAsDateOnly();
        var end = to ?? start.AddDays(CheckinQueueRules.DefaultDays);
        if (end < start || end.DayNumber - start.DayNumber + 1 > CheckinQueueRules.MaxDays)
            return this.ApiProblem(StatusCodes.Status422UnprocessableEntity, CheckinQueueErrors.PeriodInvalid, CheckinQueueErrors.PeriodInvalidMessageKey,
                CheckinQueueRules.MaxDays);
        var number = page ?? 1;
        var size = pageSize ?? CheckinQueueRules.DefaultPageSize;
        if (number < 1 || size < 1 || size > CheckinQueueRules.MaxPageSize)
            return this.ApiProblem(StatusCodes.Status422UnprocessableEntity, CheckinQueueErrors.PageInvalid, CheckinQueueErrors.PageInvalidMessageKey,
                CheckinQueueRules.MaxPageSize);

        if (await orgs.GetOrProvisionOrgIdAsync(ct) is not { } orgId || await scopes.ResolveHostScopeAsync(User, orgId, ct) is not { } scope)
            return this.ApiProblem(StatusCodes.Status403Forbidden, ProblemCodes.Forbidden, "Forbidden");

        var result = await queue.ListAsync(orgId, scope,
            new CheckinQueueQuery(filter ?? CheckinQueueFilter.ToVerify, start, end, propertyId, number, size), ct);
        return Ok(new CheckinQueuePageDto(
            result.Counts,
            [.. result.Items.Select(i => CheckinQueueItemDto.From(i, texts, code => t[$"CheckinCaseReason_{code}"].Value))],
            result.Page,
            result.PageSize,
            result.TotalCount));
    }
}

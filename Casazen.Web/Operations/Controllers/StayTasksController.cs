using Casazen.Core.Authorization;
using Casazen.Core.Features;
using Casazen.Core.Operations.Contracts;
using Casazen.Core.Operations.Services;
using Casazen.Core.Services;
using Casazen.Core.Utilities;
using Casazen.Web.Authorization;
using Casazen.Web.Infrastructure;
using Casazen.Web.Operations.DTOs;
using Casazen.Web.Operations.Mapping;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Casazen.Web.Operations.Controllers;

[ApiController]
[Route("api/stay-tasks")]
[Authorize(Policy = CasazenPolicies.BookingRead)]
[FeatureGate(FeatureFlags.StayJourney)]
[PrivateAnswer]
public sealed class StayTasksController(
    IOrgContextResolver orgs,
    IHostScopeResolver scopes,
    IHostResourceLookup resources,
    IAuthorizationService authorization,
    IStayTaskService tasks,
    StayJourneyTexts texts,
    TimeProvider clock) : ControllerBase
{
    [HttpGet]
    [ProducesResponseType(typeof(StayTaskPageDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> List(
        [FromQuery] DateOnly? from,
        [FromQuery] DateOnly? to,
        [FromQuery] StayTaskWho? who,
        [FromQuery] string? type,
        [FromQuery] Guid? propertyId,
        CancellationToken ct)
    {
        var start = from ?? clock.TodayInRomeAsDateOnly();
        var end = to ?? start.AddDays(StayTaskRules.DefaultDays);
        if (end < start || end.DayNumber - start.DayNumber + 1 > StayTaskRules.MaxDays)
            return this.ApiProblem(StatusCodes.Status422UnprocessableEntity, "stay_tasks_period_invalid", "StayTasksPeriodInvalid", StayTaskRules.MaxDays);
        var types = string.IsNullOrWhiteSpace(type)
            ? null
            : type.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToHashSet(StringComparer.Ordinal);
        if (types?.FirstOrDefault(t => !StayTaskTypes.All.Contains(t, StringComparer.Ordinal)) is { } unknown)
            return this.ApiProblem(StatusCodes.Status422UnprocessableEntity, "stay_tasks_type_invalid", "StayTasksTypeInvalid", unknown);

        if (await orgs.GetOrProvisionOrgIdAsync(ct) is not { } orgId || await scopes.ResolveHostScopeAsync(User, orgId, ct) is not { } scope)
            return this.ApiProblem(StatusCodes.Status403Forbidden, ProblemCodes.Forbidden, "Forbidden");

        var page = await tasks.ListAsync(orgId, scope, start, end, who ?? StayTaskWho.All, types, propertyId, ct);
        var decide = new Dictionary<(Guid, bool), bool>();
        async Task<bool> CanDecideAsync(Guid property, bool identity)
        {
            if (decide.TryGetValue((property, identity), out var known))
                return known;
            var resource = await resources.ForPropertyAsync(property, ct);
            var allowed = resource is not null && await authorization.IsAuthorizedAsync(
                User, resource, identity ? VerificationOperations.Decide : BookingOperations.Write);
            decide[(property, identity)] = allowed;
            return allowed;
        }

        var days = new List<StayTaskDayDto>();
        foreach (var day in page.Days)
        {
            var list = new List<StayTaskDto>();
            foreach (var task in day.Tasks)
            {
                var b = task.Booking;
                list.Add(new StayTaskDto(
                    task.Id, task.Type, b.BookingId, b.BookingCode, b.GuestName, b.PropertyId, b.PropertyName, b.PropertyShortCode, b.Arrival,
                    task.DueAt, task.Actor, task.ArrivalBlocked, texts.Text(task.Text), task.RefId,
                    task.Type != StayTaskTypes.Conflict && await CanDecideAsync(b.PropertyId, task.Type == StayTaskTypes.Identity)));
            }

            days.Add(new StayTaskDayDto(day.Day, list));
        }

        return Ok(new StayTaskPageDto(page.From, page.To, page.Counts, days));
    }
}

using Casazen.Core.Authorization;
using Casazen.Core.Features;
using Casazen.Core.Models;
using Casazen.Core.Multitenancy;
using Casazen.Core.Routines.Contracts;
using Casazen.Core.Routines.Enums;
using Casazen.Core.Services;
using Casazen.Web.Authorization;
using Casazen.Web.Infrastructure;
using Casazen.Web.Routines.DTOs;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Casazen.Web.Routines.Controllers;

/// <summary>The automations CasaZen runs by its own rules. They write to guests and owners for the whole organization, so they need its whole scope.</summary>
[ApiController]
[Route("api/host-automations")]
[FeatureGate(FeatureFlags.DashboardTodayCards)]
[Authorize(Policy = CasazenPolicies.PropertyWrite)]
[PrivateAnswer]
public sealed class HostAutomationsController(
    IHostAutomationService automations,
    ITenantContext tenantContext,
    IHostScopeResolver hostScopeResolver,
    IAuthorizationService authorization,
    ILogger<HostAutomationsController> logger) : ControllerBase
{
    private const int MaxBodyBytes = 65_536;

    [HttpGet]
    public async Task<ActionResult<IReadOnlyList<HostAutomationDto>>> List(CancellationToken ct)
    {
        var (orgId, problem) = await OrgAsync(null, ct);
        return problem is not null ? problem : Ok((await SeenAsync(await automations.ListAsync(orgId, ct), a => a.Settings.Kind)).Select(HostAutomationDto.From).ToList());
    }

    [HttpPut("{kind}")]
    [RequestSizeLimit(MaxBodyBytes)]
    public async Task<ActionResult<HostAutomationDto>> Save(HostAutomationKind kind, [FromBody] HostAutomationSettingsDto dto, CancellationToken ct)
    {
        var (orgId, problem) = await OrgAsync(kind, ct);
        if (problem is not null)
            return problem;

        var saved = await automations.SaveAsync(dto.ToSettings(orgId, kind), User.GetUserId()!, ct);
        logger.LogInformation("User {UserId} saved automation {Kind} of org {OrgId}: enabled {Enabled}, mode {Mode}",
            User.GetUserId(), kind, orgId, saved.Settings.Enabled, saved.Settings.Mode);
        return Ok(HostAutomationDto.From(saved));
    }

    [HttpPost("{kind}/preview")]
    [RequestSizeLimit(MaxBodyBytes)]
    public async Task<ActionResult<IReadOnlyList<HostAutomationCase>>> Preview(HostAutomationKind kind, [FromBody] HostAutomationSettingsDto dto, CancellationToken ct)
    {
        var (orgId, problem) = await OrgAsync(kind, ct);
        return problem is not null ? problem : Ok(await automations.PreviewAsync(dto.ToSettings(orgId, kind), ct));
    }

    [HttpPost("{kind}/run")]
    public async Task<ActionResult<HostAutomationRunResult>> Run(HostAutomationKind kind, [FromBody] RunHostAutomationDto dto, CancellationToken ct)
    {
        var (orgId, problem) = await OrgAsync(kind, ct);
        return problem is not null ? problem : Ok(await automations.RunAsync(orgId, kind, dto.SubjectId!.Value, dto.Send, User.GetUserId()!, ct));
    }

    [HttpGet("proposals")]
    public async Task<ActionResult<IReadOnlyList<HostAutomationProposal>>> Proposals(CancellationToken ct)
    {
        var (orgId, problem) = await OrgAsync(null, ct);
        return problem is not null ? problem : Ok(await SeenAsync(await automations.ProposalsAsync(orgId, ct), p => p.Kind));
    }

    [HttpGet("following")]
    public async Task<ActionResult<IReadOnlyList<HostAutomationFollowUp>>> Following(CancellationToken ct)
    {
        var (orgId, problem) = await OrgAsync(null, ct);
        return problem is not null ? problem : Ok(await SeenAsync(await automations.FollowingAsync(orgId, ct), f => f.Kind));
    }

    [HttpGet("{kind}/history")]
    public async Task<ActionResult<IReadOnlyList<HostAutomationHistoryItem>>> History(HostAutomationKind kind, CancellationToken ct)
    {
        var (orgId, problem) = await OrgAsync(kind, ct);
        return problem is not null ? problem : Ok(await automations.HistoryAsync(orgId, kind, ct));
    }

    private async Task<bool> MayWriteToOwnersAsync() =>
        (await authorization.AuthorizeAsync(User, CasazenPolicies.AgencyOwnerManage)).Succeeded;

    private async Task<IReadOnlyList<T>> SeenAsync<T>(IReadOnlyList<T> items, Func<T, HostAutomationKind> kindOf) =>
        items.All(i => kindOf(i) != HostAutomationKind.OwnerDocuments) || await MayWriteToOwnersAsync()
            ? items
            : items.Where(i => kindOf(i) != HostAutomationKind.OwnerDocuments).ToList();

    private async Task<(Guid OrgId, ObjectResult? Problem)> OrgAsync(HostAutomationKind? kind, CancellationToken ct)
    {
        if (kind == HostAutomationKind.OwnerDocuments && !await MayWriteToOwnersAsync())
            return (Guid.Empty, this.ApiProblem(StatusCodes.Status403Forbidden, ProblemCodes.Forbidden, "Forbidden"));

        if (tenantContext.OrgId is not { } orgId || orgId == Guid.Empty)
            return (Guid.Empty, this.ApiProblem(StatusCodes.Status401Unauthorized, ProblemCodes.Unauthorized, "OrgContextRequired"));

        var scope = await hostScopeResolver.ResolveHostScopeAsync(User, orgId, ct);
        if (scope is null)
            return (Guid.Empty, this.ApiProblem(StatusCodes.Status403Forbidden, ProblemCodes.Forbidden, "Forbidden"));
        return scope.IsOrgWide
            ? (orgId, null)
            : (Guid.Empty, this.ApiProblem(StatusCodes.Status403Forbidden, RoutineCodes.NeedsOrgScope, "RoutineNeedsOrgScope"));
    }
}

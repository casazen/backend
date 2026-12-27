using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Agents.Options;
using Casazen.Core.Agents.Services;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Features;
using Casazen.Core.Services;
using Casazen.Infrastructure.Agents.Jobs;
using Casazen.Infrastructure.Agents.Services.Routines;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Services;
using Hangfire;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Casazen.Infrastructure.Agents.Services;

public sealed class AgentRunStarter(
    AppDbContext db,
    IAgentSubjects subjects,
    IAgentReachReader reaches,
    IAgentRealtimePublisher realtime,
    IFeatureFlags featureFlags,
    IConfiguration configuration,
    IOptions<AgentEngineOptions> options,
    TimeProvider clock,
    ILogger<AgentRunStarter> logger,
    IBackgroundJobClient? jobs = null) : IAgentRunStarter
{
    public async Task<AgentRunStart> StartAsync(AgentRunRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (!featureFlags.IsOn(FeatureFlags.AgentEngine) || !await CommercialModuleAccess.HasAsync(db, request.OrgId, CommercialAddon.Ai, configuration, ct))
            return NotAvailable;

        var flow = await db.AgentFlows.AsNoTracking()
            .FirstOrDefaultAsync(f => f.Id == request.FlowId && f.OrgId == request.OrgId && f.DeletedAt == null && f.Status == AgentFlowStatus.Active, ct);
        if (flow is null)
            return NotAvailable;

        var version = await db.AgentFlowVersions.AsNoTracking().FirstOrDefaultAsync(v => v.FlowId == flow.Id && v.Number == flow.ActiveVersion, ct);
        if (version is null || AgentFlowDefinition.FromStored(version.DefinitionJson) is not { } definition || definition.IsOnlyRoutine())
            return NotAvailable;

        definition = await AgentRoutineStart.FillAsync(db, request.OrgId, definition, ct);
        if (await subjects.ReadAsync(request.OrgId, request.Subject.Type, request.Subject.Id, ct) is not { } state || (state.IsOver && !WorksOnCancelled(definition)))
            return NotAvailable;
        // A flow without a list works on the houses its owner reaches. One that names the house works there whoever runs it: when its owner is missing, or may no longer
        // open the house, the run opens all the same and the engine gives the flow to an administrator first.
        if (state.Subject.PropertyId is { } house
            && (flow.PropertyIds is { } houses
                ? !houses.Contains(house)
                : await reaches.ReachAsync(request.OrgId, flow.OwnerUserId, ct) is { } reach && !reach.Reaches(house)))
            return NotAvailable;

        if (await ExistingAsync(request, ct) is { } known)
            return known;

        var now = clock.GetUtcNow().UtcDateTime;
        var dueBy = await AgentRunDeadline.DueByAsync(subjects, request.OrgId, state.Subject, definition, ct);
        var run = new AgentRun
        {
            OrgId = request.OrgId,
            FlowId = flow.Id,
            FlowVersionId = version.Id,
            FlowVersionNumber = version.Number,
            SubjectType = state.Subject.Type,
            SubjectId = state.Subject.Id,
            PropertyId = state.Subject.PropertyId,
            BookingId = state.Subject.BookingId,
            TriggerKind = request.Trigger,
            TriggerKey = request.TriggerKey,
            OwnerUserId = flow.OwnerUserId,
            Specialist = AgentSpecialistCatalog.Of(definition),
            StartedAt = now,
            NextStepAt = now,
            Deadline = await AgentRunDeadline.OfAsync(db, request.OrgId, definition, dueBy, now, options.Value, ct),
            DryRun = flow.Autonomy == AgentAutonomy.TestOnly,
            StateJson = AgentJson.Serialize(new AgentRunState { DueBy = dueBy, ServiceRequestId = request.Subject.ServiceRequestId }),
        };
        db.AgentRuns.Add(run);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { ConstraintName: AgentRun.ActiveSubjectIndexName or AgentRun.TriggerIndexName })
        {
            db.Entry(run).State = EntityState.Detached;
            return await ExistingAsync(request, ct) ?? NotAvailable;
        }

        logger.LogInformation(
            "Agent run {RunId} of flow {FlowId} version {Version} opened in org {OrgId} by {Trigger} on {SubjectType} {SubjectId}",
            run.Id, flow.Id, version.Number, run.OrgId, run.TriggerKind, run.SubjectType, run.SubjectId);
        await ScheduleAsync(run.OrgId, run.Id, ct);
        await realtime.RunChangedAsync(run.OrgId, run.Id, run.FlowId, run.PropertyId, run.Status, ct);
        return new AgentRunStart(AgentRunStartOutcome.Started, run);
    }

    // Without the job the run is not lost: the sweep finds it by its hour.
    public Task ScheduleAsync(Guid orgId, Guid runId, CancellationToken ct)
    {
        jobs?.Enqueue<AgentRunJob>(job => job.RunAsync(orgId, runId, CancellationToken.None));
        return Task.CompletedTask;
    }

    /// <summary>A flow born from a cancellation works on what everybody else leaves.</summary>
    internal static bool WorksOnCancelled(AgentFlowDefinition definition) =>
        definition.Triggers.Any(trigger => trigger.Event == AgentVocabulary.NameOf(RoutineEventType.BookingCanceled));

    private async Task<AgentRunStart?> ExistingAsync(AgentRunRequest request, CancellationToken ct)
    {
        if (await db.AgentRuns.AsNoTracking().FirstOrDefaultAsync(r => r.FlowId == request.FlowId && r.TriggerKey == request.TriggerKey, ct) is { } same)
            return new AgentRunStart(AgentRunStartOutcome.AlreadyStarted, same);

        return await db.AgentRuns.AsNoTracking()
            .Where(r => r.FlowId == request.FlowId && r.SubjectType == request.Subject.Type && r.SubjectId == request.Subject.Id)
            .Where(AgentFlowRules.IsActive)
            .FirstOrDefaultAsync(ct) is { } active
            ? new AgentRunStart(AgentRunStartOutcome.AlreadyActive, active)
            : null;
    }

    private static AgentRunStart NotAvailable { get; } = new(AgentRunStartOutcome.NotAvailable, null);
}

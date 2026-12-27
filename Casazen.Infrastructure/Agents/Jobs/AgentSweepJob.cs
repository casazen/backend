using System.Globalization;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Options;
using Casazen.Core.Features;
using Casazen.Core.Multitenancy;
using Casazen.Infrastructure.Agents.Services;
using Casazen.Infrastructure.Data;
using Hangfire;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Casazen.Infrastructure.Agents.Jobs;

/// <summary>What no event brings: the hour of a wait, the end of a deadline, a schedule, a step whose job was lost, a question that did not reach the queue.</summary>
[DisableConcurrentExecution(timeoutInSeconds: 60)]
public sealed class AgentSweepJob(
    AppDbContext db, IServiceScopeFactory scopes, IFeatureFlags featureFlags, IOptions<AgentEngineOptions> options, TimeProvider clock, ILogger<AgentSweepJob> logger)
{
    public const string RecurringJobId = "agent-sweep";
    public const string Cron = "* * * * *";

    private const int Batch = 500;

    private static readonly TimeSpan PublishDelay = TimeSpan.FromMinutes(1);

    [AutomaticRetry(Attempts = 0, OnAttemptsExceeded = AttemptsExceededAction.Delete)]
    public async Task ExecuteAsync(CancellationToken ct)
    {
        if (!featureFlags.IsOn(FeatureFlags.AgentEngine))
            return;

        var now = clock.GetUtcNow().UtcDateTime;
        await FireSchedulesAsync(now, ct);
        await EndWaitsAsync(now, ct);
        await PublishLostQuestionsAsync(now, ct);
        await WakeParkedRunsAsync(now, ct);
        await PushDueRunsAsync(now, ct);
    }

    private async Task FireSchedulesAsync(DateTime now, CancellationToken ct)
    {
        var due = await db.AgentTriggers.IgnoreQueryFilters([AppDbContext.TenantQueryFilter]).AsNoTracking()
            .Where(trigger => trigger.Kind == AgentTriggerKind.Schedule && trigger.RevokedAt == null && trigger.Time != null && trigger.NextFireAt <= now)
            .Join(
                db.AgentFlows.IgnoreQueryFilters([AppDbContext.TenantQueryFilter]).Where(flow => flow.Status == AgentFlowStatus.Active && flow.DeletedAt == null),
                trigger => trigger.FlowId, flow => flow.Id, (trigger, _) => trigger)
            .OrderBy(trigger => trigger.NextFireAt).Take(Batch)
            .ToListAsync(ct);
        foreach (var trigger in due)
        {
            var moment = trigger.NextFireAt!.Value;
            await ForOrgAsync(trigger.OrgId, trigger.Id, async services =>
            {
                if (now - moment <= TimeSpan.FromHours(options.Value.ScheduleCatchUpHours))
                {
                    await services.GetRequiredService<IAgentRunStarter>().StartAsync(
                        new AgentRunRequest(
                            trigger.OrgId, trigger.FlowId, new AgentSubject(AgentSubjectTypes.Organization, trigger.OrgId), AgentTriggerKind.Schedule,
                            string.Create(CultureInfo.InvariantCulture, $"schedule:{trigger.Id:N}:{moment:yyyyMMddHHmm}")),
                        ct);
                }

                // After the run, never before: if this is lost the same moment comes back, and its key opens nothing twice.
                var next = AgentSchedule.Next(trigger.Days, trigger.Time!.Value, now);
                await services.GetRequiredService<AppDbContext>().AgentTriggers
                    .Where(row => row.Id == trigger.Id && row.NextFireAt == moment)
                    .ExecuteUpdateAsync(set => set.SetProperty(row => row.NextFireAt, next).SetProperty(row => row.LastFiredAt, now), ct);
            });
        }
    }

    private async Task EndWaitsAsync(DateTime now, CancellationToken ct)
    {
        var due = await db.AgentWaits.IgnoreQueryFilters([AppDbContext.TenantQueryFilter]).AsNoTracking()
            .Where(wait => wait.ResolvedAt == null && (wait.WakeAt <= now || wait.Deadline <= now))
            .OrderBy(wait => wait.CreatedAt).Take(Batch)
            .Select(wait => new { wait.Id, wait.OrgId, Expired = wait.Deadline <= now })
            .ToListAsync(ct);
        foreach (var wait in due)
        {
            await ForOrgAsync(wait.OrgId, wait.Id, services =>
                services.GetRequiredService<IAgentQuestions>().WakeAsync(wait.OrgId, wait.Id, wait.Expired ? AgentAnswerOptions.Expired : AgentAnswerOptions.Time, null, ct));
        }
    }

    private async Task PublishLostQuestionsAsync(DateTime now, CancellationToken ct)
    {
        var before = now - PublishDelay;
        var lost = await db.AgentWaits.IgnoreQueryFilters([AppDbContext.TenantQueryFilter]).AsNoTracking()
            .Where(wait => wait.ResolvedAt == null && wait.Kind == AgentWaitKind.Confirmation && wait.ApprovalItemId == null && wait.CreatedAt <= before)
            .OrderBy(wait => wait.CreatedAt).Take(Batch)
            .Select(wait => new { wait.Id, wait.OrgId })
            .ToListAsync(ct);
        foreach (var wait in lost)
            await ForOrgAsync(wait.OrgId, wait.Id, services => services.GetRequiredService<IAgentQuestions>().PublishAsync(wait.OrgId, wait.Id, ct));
    }

    // A pause parks the runs of a flow, and the restart wakes the ones it finds parked. A step that read the flow while it was paused parks its run after the restart has
    // looked: nobody else would wake it, and no new run could open on the same case.
    private async Task WakeParkedRunsAsync(DateTime now, CancellationToken ct)
    {
        var parked = await db.AgentRuns.IgnoreQueryFilters([AppDbContext.TenantQueryFilter]).AsNoTracking()
            .Where(run => run.Status == AgentRunStatus.Running && run.NextStepAt == null)
            .Join(
                db.AgentFlows.IgnoreQueryFilters([AppDbContext.TenantQueryFilter]).Where(flow => flow.Status == AgentFlowStatus.Active && flow.DeletedAt == null),
                run => run.FlowId, flow => flow.Id, (run, _) => run)
            .OrderBy(run => run.StartedAt).Take(Batch)
            .Select(run => new { run.Id, run.OrgId })
            .ToListAsync(ct);
        foreach (var run in parked)
        {
            await ForOrgAsync(run.OrgId, run.Id, services =>
                services.GetRequiredService<AppDbContext>().AgentRuns
                    .Where(row => row.Id == run.Id && row.Status == AgentRunStatus.Running && row.NextStepAt == null)
                    .ExecuteUpdateAsync(set => set.SetProperty(row => row.NextStepAt, now).SetProperty(row => row.StatusCode, (string?)null), ct));
        }
    }

    private async Task PushDueRunsAsync(DateTime now, CancellationToken ct)
    {
        var due = await db.AgentRuns.IgnoreQueryFilters([AppDbContext.TenantQueryFilter]).AsNoTracking()
            .Where(run => run.Status == AgentRunStatus.Running && run.NextStepAt <= now)
            .OrderBy(run => run.NextStepAt).Take(Batch)
            .Select(run => new { run.Id, run.OrgId })
            .ToListAsync(ct);
        foreach (var run in due)
            await ForOrgAsync(run.OrgId, run.Id, services => services.GetRequiredService<IAgentRunStarter>().ScheduleAsync(run.OrgId, run.Id, ct));
    }

    // One case that goes wrong does not hold the others.
    private async Task ForOrgAsync(Guid orgId, Guid id, Func<IServiceProvider, Task> work)
    {
        await using var scope = scopes.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<IBackgroundTenantScope>().EnterOrg(orgId);
        try
        {
            await work(scope.ServiceProvider);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "The agent sweep failed on {Id} of org {OrgId}", id, orgId);
        }
    }
}

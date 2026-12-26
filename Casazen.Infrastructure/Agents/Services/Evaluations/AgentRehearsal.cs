using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Multitenancy;
using Casazen.Infrastructure.Agents.Jobs;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Jobs;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Casazen.Infrastructure.Agents.Services.Evaluations;

public sealed record RehearsalQuestion(Guid WaitId, string Code, string Text, string Raw);

/// <summary>What the person answers: a yes, a no, or words.</summary>
public sealed record RehearsalReply(string Option, string? Words = null)
{
    public static RehearsalReply Yes { get; } = new(AgentAnswerOptions.Approve);

    public static RehearsalReply No { get; } = new(AgentAnswerOptions.Reject);

    public static RehearsalReply Says(string words) => new(AgentAnswerOptions.Approve, words);
}

/// <summary>
/// The hours of one organization, without its jobs and without waiting for them: the engine works, the people answer, the clock jumps to the next moment that matters. Every step has its own
/// services, as after a restart.
/// </summary>
public sealed class AgentRehearsal(IServiceProvider services, TimeProvider clock, Action<DateTime> moveTo, Guid orgId, string userId)
{
    private const int MaxTurns = 200;
    private const int MaxRounds = 60;

    private readonly HashSet<Guid> _left = [];

    /// <summary><c>null</c> leaves the question open, for good.</summary>
    public Func<RehearsalQuestion, Task<RehearsalReply?>> Person { get; set; } = _ => Task.FromResult<RehearsalReply?>(null);

    /// <summary>The guests and the suppliers: whether one of them did something before that moment, the next one in which the engine has something to do.</summary>
    public Func<DateTime?, Task<bool>> Others { get; set; } = _ => Task.FromResult(false);

    /// <summary>What to say of a case that never ends.</summary>
    public Func<Task<string>> Story { get; set; } = () => Task.FromResult(string.Empty);

    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    public async Task LiveAsync(DateTime until, CancellationToken ct = default)
    {
        for (var turn = 0; turn < MaxTurns; turn++)
        {
            await SettleAsync(ct);
            if (await PersonAnswersAsync(ct))
                continue;
            var wake = await NextWakeAsync(ct);
            if (await Others(wake))
                continue;
            if (wake is not { } moment || moment > until)
                return;

            moveTo(moment > Now ? moment : Now.AddMinutes(1));
            await InScopeAsync(scope => scope.GetRequiredService<AgentSweepJob>().ExecuteAsync(ct));
        }

        throw new InvalidOperationException($"The case never ends.\n{await Story()}");
    }

    public async Task SettleAsync(CancellationToken ct = default)
    {
        for (var round = 0; round < MaxRounds; round++)
        {
            await InScopeAsync(scope => ActivatorUtilities.CreateInstance<OutboxDispatcherJob>(scope).ExecuteAsync(ct));
            var moved = false;
            foreach (var runId in await OpenRunsAsync(ct))
            {
                while (await InOrgAsync(scope => scope.GetRequiredService<IAgentRunEngine>().TickAsync(runId, ct)) == AgentTickResult.Stepped)
                {
                    ct.ThrowIfCancellationRequested();
                    moved = true;
                }
            }

            if (!moved && !await HasNewsAsync(ct))
                return;
        }

        throw new InvalidOperationException($"The engine never rests.\n{await Story()}");
    }

    /// <summary>Nothing of a case may wake up in the next one.</summary>
    public Task EndAsync(CancellationToken ct = default) => InOrgAsync(async scope =>
    {
        var db = scope.GetRequiredService<AppDbContext>();
        var now = Now;
        var open = db.AgentRuns.Where(run => run.OrgId == orgId).Where(AgentFlowRules.IsActive);
        await db.AgentFlows.Where(flow => flow.OrgId == orgId && flow.Status == AgentFlowStatus.Active).ExecuteUpdateAsync(set => set.SetProperty(flow => flow.Status, AgentFlowStatus.Paused), ct);
        await db.Routines.Where(routine => routine.OrgId == orgId && routine.Active).ExecuteUpdateAsync(set => set.SetProperty(routine => routine.Active, false), ct);
        await db.AgentWaits.Where(wait => wait.ResolvedAt == null && open.Select(run => run.Id).Contains(wait.RunId)).ExecuteUpdateAsync(set => set.SetProperty(wait => wait.ResolvedAt, now), ct);
        return await open.ExecuteUpdateAsync(set => set.SetProperty(run => run.Status, AgentRunStatus.Cancelled).SetProperty(run => run.EndedAt, now), ct);
    });

    public async Task<T> InOrgAsync<T>(Func<IServiceProvider, Task<T>> work)
    {
        ArgumentNullException.ThrowIfNull(work);
        await using var scope = services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<IBackgroundTenantScope>().EnterOrg(orgId);
        return await work(scope.ServiceProvider);
    }

    public async Task InScopeAsync(Func<IServiceProvider, Task> work)
    {
        ArgumentNullException.ThrowIfNull(work);
        await using var scope = services.CreateAsyncScope();
        await work(scope.ServiceProvider);
    }

    private async Task<bool> PersonAnswersAsync(CancellationToken ct)
    {
        var waits = await InOrgAsync(scope => scope.GetRequiredService<AppDbContext>().AgentWaits.AsNoTracking()
            .Where(wait => wait.OrgId == orgId && wait.ResolvedAt == null && (wait.Kind == AgentWaitKind.Confirmation || wait.Kind == AgentWaitKind.Reply)).ToListAsync(ct));
        foreach (var wait in waits.Where(wait => !_left.Contains(wait.Id)))
        {
            if (await Person(new RehearsalQuestion(wait.Id, wait.Code, TextOf(wait), wait.QuestionJson ?? string.Empty)) is not { } reply)
            {
                _left.Add(wait.Id);
                continue;
            }

            var value = reply.Words is null ? null : (System.Text.Json.JsonElement?)AgentJson.ToElement(reply.Words);
            var result = await InOrgAsync(scope => scope.GetRequiredService<IAgentQuestions>().AnswerAsync(orgId, wait.Id, userId, reply.Option, value, ct));
            return result == AgentAnswerResult.Answered ? true : throw new InvalidOperationException($"The answer to {wait.Code} was not taken: {result}.\n{await Story()}");
        }

        return false;
    }

    private static string TextOf(AgentWait wait) =>
        wait.QuestionJson is { } json && AgentJson.Read<AgentQuestion>(json) is { Detail: { } detail } ? detail : string.Empty;

    private Task<List<Guid>> OpenRunsAsync(CancellationToken ct) => InOrgAsync(scope =>
        scope.GetRequiredService<AppDbContext>().AgentRuns.AsNoTracking().Where(AgentFlowRules.IsActive).Where(run => run.OrgId == orgId).Select(run => run.Id).ToListAsync(ct));

    private Task<bool> HasNewsAsync(CancellationToken ct) => InOrgAsync(scope =>
        scope.GetRequiredService<AppDbContext>().OutboxEvents.AsNoTracking().AnyAsync(row => row.OrgId == orgId && row.DispatchedAt == null && !row.DeadLettered, ct));

    private Task<DateTime?> NextWakeAsync(CancellationToken ct) => InOrgAsync(async scope =>
    {
        var db = scope.GetRequiredService<AppDbContext>();
        var runs = await db.AgentRuns.AsNoTracking().Where(AgentFlowRules.IsActive).Where(run => run.OrgId == orgId).ToListAsync(ct);
        var ids = runs.Select(run => run.Id).ToList();
        var waits = await db.AgentWaits.AsNoTracking().Where(wait => ids.Contains(wait.RunId) && wait.ResolvedAt == null).ToListAsync(ct);
        return runs.Select(run => run.NextStepAt).Concat(waits.Select(wait => wait.WakeAt)).Concat(waits.Select(wait => (DateTime?)wait.Deadline)).OfType<DateTime>().Order()
            .Cast<DateTime?>().FirstOrDefault();
    });
}

using System.Diagnostics;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Multitenancy;
using Casazen.Core.Services;
using Casazen.Infrastructure.Agents.Services.Observability;
using Casazen.Infrastructure.Agents.Services.Steps;
using Casazen.Infrastructure.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.Agents.Services;

/// <summary>Finds who runs a step and runs it, for the real runs and for the trials alike. Whatever goes wrong comes back as a result with its code.</summary>
public sealed class AgentStepDispatcher(IServiceScopeFactory scopes, ILogger<AgentStepDispatcher> logger)
{
    public async Task<AgentStepResult> ExecuteAsync(AgentStepContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);

        var started = Stopwatch.GetTimestamp();
        using var span = AgentTelemetry.StartStep(context);
        var result = await RunAsync(context, ct);
        AgentTelemetry.End(span, result.Outcome, result.ReasonCode);
        span?.SetTag(AgentTelemetryNames.Tokens, result.Tokens);

        // A trial is not work: it has its span, and no place in the counts.
        if (context.RunId is not null && result.Progress != AgentStepProgress.Decided)
            AgentMetrics.StepEnded(context.Step.Kind, result.Outcome, Stopwatch.GetElapsedTime(started));
        return result;
    }

    // A scope of its own: what an executor tracks or leaves half saved never mixes with the state of the run.
    private async Task<AgentStepResult> RunAsync(AgentStepContext context, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<IBackgroundTenantScope>().EnterOrg(context.OrgId);
        using var credit = AiCreditScope.Enter(context.OrgId);
        using var cause = context.RunId is { } runId ? AgentRunScope.Enter(runId) : null;
        var day = context.RunId is null ? null : scope.ServiceProvider.GetService<AgentFlowBudget>();
        using var spending = AgentSpending.Enter(context.TokensLeft, context.TokenPurpose, day is null ? null : token => day.HasRoomAsync(context.OrgId, context.FlowId, token));
        var executor = scope.ServiceProvider.GetServices<IAgentStepExecutor>().LastOrDefault(known => known.Kind == context.Step.Kind);
        if (executor is null)
        {
            logger.LogWarning("Flow {FlowId} of org {OrgId} has a step of kind {Kind}, which nothing here can run", context.FlowId, context.OrgId, context.Step.Kind);
            return AgentStepResult.ToPerson(AgentReasons.ExecutorMissing);
        }

        try
        {
            var result = await executor.ExecuteAsync(context, ct);
            // What a step concluded without a reading it asked for is not to be trusted: a person goes on from here.
            if (spending.StoppedBy is { } limit && result.Progress != AgentStepProgress.HandOver)
                result = AgentStepResult.ToPerson(limit) with { Tool = result.Tool, ToolVersion = result.ToolVersion, Input = result.Input };
            return result with { Tokens = result.Tokens + spending.Tokens };
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogError(
                ex, "Step {StepKey} ({Kind}) of flow {FlowId}, run {RunId} of org {OrgId} raised an error", context.Step.Key, context.Step.Kind, context.FlowId, context.RunId, context.OrgId);
            return AgentStepResult.Fail(AgentReasons.StepError, transient: true) with { Tokens = spending.Tokens };
        }
    }
}

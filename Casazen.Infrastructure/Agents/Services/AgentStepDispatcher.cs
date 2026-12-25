using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Multitenancy;
using Casazen.Core.Services;
using Casazen.Infrastructure.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.Agents.Services;

/// <summary>Finds who runs a step and runs it, for the real runs and for the trials alike. Whatever goes wrong comes back as a result with its code.</summary>
public sealed class AgentStepDispatcher(IServiceScopeFactory scopes, ILogger<AgentStepDispatcher> logger)
{
    // A scope of its own: what an executor tracks or leaves half saved never mixes with the state of the run.
    public async Task<AgentStepResult> ExecuteAsync(AgentStepContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);

        await using var scope = scopes.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<IBackgroundTenantScope>().EnterOrg(context.OrgId);
        using var credit = AiCreditScope.Enter(context.OrgId);
        using var cause = context.RunId is { } runId ? AgentRunScope.Enter(runId) : null;
        var executor = scope.ServiceProvider.GetServices<IAgentStepExecutor>().LastOrDefault(known => known.Kind == context.Step.Kind);
        if (executor is null)
        {
            logger.LogWarning("Flow {FlowId} of org {OrgId} has a step of kind {Kind}, which nothing here can run", context.FlowId, context.OrgId, context.Step.Kind);
            return AgentStepResult.ToPerson(AgentReasons.ExecutorMissing);
        }

        try
        {
            return await executor.ExecuteAsync(context, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogError(
                ex, "Step {StepKey} ({Kind}) of flow {FlowId}, run {RunId} of org {OrgId} raised an error", context.Step.Key, context.Step.Kind, context.FlowId, context.RunId, context.OrgId);
            return AgentStepResult.Fail(AgentReasons.StepError, transient: true);
        }
    }
}

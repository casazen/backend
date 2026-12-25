using Casazen.Core.Entities;
using Casazen.Core.Exceptions;
using Casazen.Core.Features;
using Casazen.Core.Models;
using Casazen.Core.Routines.Contracts;
using Casazen.Core.Routines.Models;
using Casazen.Core.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.Services;

public partial class RoutineService
{
    public async Task<RoutineExecution?> RunForAgentAsync(RoutineAgentCall call, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(call);
        ArgumentException.ThrowIfNullOrWhiteSpace(call.EventId);

        var routine = featureFlags.IsEnabled(FeatureFlags.Routines)
            ? await db.Routines.FirstOrDefaultAsync(r => r.Id == call.RoutineId && r.OrgId == call.OrgId, cancellationToken)
            : null;
        if (routine is null)
            throw new NotFoundException($"Routine {call.RoutineId} not found") { Code = RoutineCodes.NotFound, MessageKey = "RoutineNotFound" };

        var agentAccess = await HasAgentAccessAsync(call.OrgId, cancellationToken);
        using (AiCreditScope.Enter(call.OrgId))
        {
            return await ExecuteRoutineAsync(routine, call.EventId, RoutinePayload.Normalize(call.Payload), agentAccess, cancellationToken, call.AgentRunId);
        }
    }

    private async Task<bool> IsTakenByFlowAsync(
        Routine routine, string eventId, IReadOnlyDictionary<string, object?> payload, bool agentAccess, CancellationToken cancellationToken)
    {
        if (flowGate is null || routine.AgentFlowId is null)
            return false;

        switch (await flowGate.StartOfAsync(routine, cancellationToken))
        {
            case RoutineStart.ByItself:
                return false;
            case RoutineStart.OnlyInsideFlow:
                return true;
        }

        // Without the AI module the flow does not run either: the routine records why nothing happened, as it always did.
        if (!agentAccess)
            return false;
        if (await ExecutionOfAsync(routine, eventId, cancellationToken) is not null)
            return true;

        return await EvaluateConditionAsync(routine, RunOn(routine.OrgId, payload), cancellationToken) switch
        {
            ConditionVerdict.NotMet => true,
            ConditionVerdict.Met => await flowGate.StartFlowAsync(routine, eventId, payload, cancellationToken),
            _ => false,
        };
    }

    private Task<RoutineExecution?> ExecutionOfAsync(Routine routine, string eventId, CancellationToken cancellationToken) =>
        db.RoutineExecutions.AsNoTracking()
            .FirstOrDefaultAsync(e => e.OrgId == routine.OrgId && e.RoutineId == routine.Id && e.EventId == eventId, cancellationToken);

    private Run RunOn(Guid orgId, IReadOnlyDictionary<string, object?> payload) =>
        new(db, orgId, payload, contactIndex, crmOptions?.Value.OtaForwardDomains, CrmReachability.For(featureFlags));
}

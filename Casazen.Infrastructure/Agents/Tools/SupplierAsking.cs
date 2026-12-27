using Casazen.Core.Agents;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Models;

namespace Casazen.Infrastructure.Agents.Tools;

/// <summary>
/// Everything with which a flow can send a request to a supplier. A trial of a flow with none of it looks at the requests that others had sent. A new tool that sends one goes in
/// <see cref="Tools"/>.
/// </summary>
public static class SupplierAsking
{
    public static IReadOnlySet<string> Tools { get; } = new HashSet<string>(StringComparer.Ordinal) { SupplierRequestTool.Name, SupplierReplaceTool.Name };

    /// <summary>What works on a request that is already there: in a trial its effect is not seen, as for a request that was never sent.</summary>
    public static IReadOnlySet<string> OnAJob { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        SupplierRemindTool.Name, SupplierAcceptOfferTool.Name, SupplierDeclineOfferTool.Name, CleaningMoveTool.Name, CleaningAskProofTool.Name,
    };

    public static bool WorksOnAJob(string function) => Tools.Contains(function) || OnAJob.Contains(function);

    /// <param name="scriptFunctions">The functions the scripts of these steps may call.</param>
    /// <param name="routineActions">The actions of the routines of these steps.</param>
    public static bool IsIn(IReadOnlyList<AgentFlowStep> steps, IEnumerable<string> scriptFunctions, IEnumerable<RoutineAction> routineActions)
    {
        ArgumentNullException.ThrowIfNull(steps);
        return steps.SelectMany(step => step.Tools).Concat(scriptFunctions).Any(Tools.Contains)
            || steps.Any(step => step is { Kind: AgentStepKind.Builtin, Target: AgentBuiltinKeys.UsualCleaning })
            || routineActions.Any(action => action.Type == RoutineActionType.CreateCleaningRequest);
    }
}

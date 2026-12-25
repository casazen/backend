using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Models;

namespace Casazen.Infrastructure.Agents.Services.Routines;

/// <summary>What the engine of the routines wrote, in the words of the steps: the same for the log of a routine and for a routine inside a flow.</summary>
internal static class AgentRoutineResults
{
    public static string ToolOf(RoutineActionType type) => $"routine.{type}";

    public static AgentStepOutcome? OutcomeOf(string outcome) => outcome switch
    {
        RoutineActionOutcomes.Done => AgentStepOutcome.Ok,
        RoutineActionOutcomes.Failed => AgentStepOutcome.Failed,
        RoutineActionOutcomes.Waiting => null,
        _ => AgentStepOutcome.Skipped,
    };

    public static string CodeOf(RoutineActionResult action) => AgentRoutineReasons.OfRoutine(action.Code ?? action.Outcome);

    public static string CodeOf(string outcome, RoutineExecutionResult result) => outcome switch
    {
        RoutineExecutionOutcomes.Failed when result.Actions.LastOrDefault(action => action.Outcome == RoutineActionOutcomes.Failed) is { } failed && result.Code is null => CodeOf(failed),
        RoutineExecutionOutcomes.Failed => AgentRoutineReasons.OfRoutine(result.Code ?? RoutineCodes.ActionError),
        RoutineExecutionOutcomes.Waiting => AgentRoutineReasons.Waiting,
        RoutineExecutionOutcomes.Success when result.Actions.Any(DidIt) => AgentRoutineReasons.Done,
        RoutineExecutionOutcomes.Success when result.Actions.Any(action => action.Outcome == RoutineActionOutcomes.Simulated) => AgentRoutineReasons.TestMode,

        // One reason for everything that was left out is worth more than «nothing to do».
        RoutineExecutionOutcomes.Success => result.Actions.Select(action => action.Code).OfType<string>().Distinct().ToList() is [var only] ? AgentRoutineReasons.OfRoutine(only) : AgentRoutineReasons.NothingToDo,
        _ => AgentRoutineReasons.Running,
    };

    // The wait between two actions is not a work done.
    public static bool DidIt(RoutineActionResult action) => action.Outcome == RoutineActionOutcomes.Done && action.Type != RoutineActionType.Wait;
}

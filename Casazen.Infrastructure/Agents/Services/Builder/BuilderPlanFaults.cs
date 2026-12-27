using System.Collections.Frozen;
using Casazen.Core.Agents;

namespace Casazen.Infrastructure.Agents.Services.Builder;

/// <summary>
/// What the model reads when the shape of a flow is refused. The code alone left it to guess what to write instead, and the next answer was often wrong in the same place: here it
/// is told what the member is for and how to say what it meant.
/// </summary>
internal static class BuilderPlanFaults
{
    private static readonly FrozenDictionary<string, string> Words = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["step.on_reject_invalid"] =
            $"onReject only sends the work back to a step this one comes after, to have it done again: to is its key, max from 1 to {AgentFlowDefinitionValidator.HighestRevisionLimit}. "
            + "To do something when this step says no, take onReject out and give the step that does it when \"step.KEY.rejected\" with the key of this one",
        ["step.after_unknown"] = "after names a step that is not in this flow, or the step itself. Write only keys of steps that are there",
        ["step.when_unknown"] = "when can only be a check of the list, \"deadline.at_risk\", or \"step.KEY.OUTCOME\" with the key of a step that is there and the outcome ok, rejected, failed or skipped",
        ["steps.cycle"] = "the steps wait for each other in a circle. In after a step names only steps that run before it",
        ["step.key_duplicate"] = "another step has this key. Each step has its own",
        ["step.key_invalid"] = "a key is made of small letters, digits and dashes",
        ["step.checks_missing"] = "a check step needs in checks at least one check of the list",
        ["step.check_unknown"] = "this is not a check of the list",
        ["goal.check_unknown"] = "this is not a check of the list",
        ["step.message_missing"] = "a confirm step needs in message what the person reads",
        ["step.target_missing"] = "target has to be one of the list of its kind",
        ["step.tools_missing"] = "an agent needs in tools the functions it may call",
        ["step.tools_too_many"] = $"at most {AgentFlowDefinitionValidator.MaxToolsPerAgent} functions in one step",
        ["steps.too_many"] = $"at most {AgentFlowDefinitionValidator.MaxSteps} steps",
        ["agents.too_many"] = $"at most {AgentFlowDefinitionValidator.MaxAgents} agent steps: what follows rules is a script",
        ["trigger.event_unknown"] = "this is not a start of the list",
        ["trigger.offset_invalid"] = "offsetHours goes with the starts of the list that need it, and only with them",
        ["trigger.time_invalid"] = "time is written HH:mm",
        ["trigger.days_invalid"] = "days go from 1 (Monday) to 7, each once",
        ["trigger.duplicate"] = "the same start is written twice",
        ["triggers.too_many"] = $"at most {AgentFlowDefinitionValidator.MaxTriggers} starts",
    }.ToFrozenDictionary(StringComparer.Ordinal);

    public static IReadOnlyCollection<string> Explained => Words.Keys;

    public static string Of(string code) => Words.GetValueOrDefault(code, code);
}

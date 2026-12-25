using System.Text.Json;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Improvement;
using Casazen.Core.Agents.Models;
using Casazen.Core.Features;
using Casazen.Infrastructure.Agents.Services.Steps.Pilots;

namespace Casazen.Infrastructure.Agents.Services.Steps;

/// <summary>Reads a step in the words of a learned way, the same for a case under way and for one that is over.</summary>
public sealed class AgentStepWays(IAgentToolCatalog catalog, IAgentSkillCatalog skills, IFeatureFlags featureFlags)
{
    public bool IsOn => featureFlags.IsOn(FeatureFlags.AgentDistillation);

    /// <summary>What the code already knows how to do in this step. <c>null</c> whenever the AI has something to understand.</summary>
    public AgentPilotMove? NextOf(AgentStepContext context, IReadOnlyList<AgentRecalledMemory> memories, string? language)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(memories);

        var memory = context.Memory;
        if (context.Step.Way is not { } way || !IsOn || memory.Note is not null || memory.Answers.Count > 0 || memories.Any(one => one.Contradicted)
            || way.Fit != FitOf(context.Definition, context.Step) || (way.Ends && !AgentClosing.IsPossible(context.Definition, context.Step.Key)))
            return null;

        var work = WorkOf(context.Definition, context.Step, context.Subject, memory, context.Now, context.Deadline, memories, context.Outputs);
        return AgentWayFollower.Next(way, work, context.DryRun) switch
        {
            null => null,
            { Tool: { } tool, Input: { } input } => AgentPilotMove.Do(tool, input),
            _ => AgentPilotMove.Done(AgentPilotTexts.Get("WayDone", language)),
        };
    }

    /// <summary>Everything the agent of the step is told that does not depend on the case. A release that changes a skill or a function changes it too.</summary>
    public string FitOf(AgentFlowDefinition definition, AgentFlowStep step)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(step);

        return AgentJson.Fingerprint("fit", AgentJson.ToElement(new
        {
            system = AgentStepPrompt.SystemOf(step, skills),
            goal = definition.Goal?.Text,
            task = step.Message,
            step.Input,
            step.After,
            tools = step.Tools.Order(StringComparer.Ordinal).Select(tool => $"{tool}@{catalog.Find(tool)?.Descriptor.Version}"),
        }));
    }

    public static AgentWorkCase WorkOf(
        AgentFlowDefinition definition, AgentFlowStep step, AgentSubject subject, AgentStepMemory memory, DateTime startedAt, DateTime deadline, IReadOnlyList<AgentRecalledMemory> memories,
        IReadOnlyDictionary<string, JsonElement> outputs)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(step);
        ArgumentNullException.ThrowIfNull(memory);

        var told = AgentJson.ToElement(memories.Select(AgentStepRecall.Told));
        return new AgentWorkCase(
            subject, memory.StartedAt ?? startedAt, deadline, string.Join('\n', definition.Goal?.Text, step.Message, told.GetRawText()), AgentJson.Fingerprint("memories", told),
            AgentStepPrompt.BeforeOf(step, outputs), [.. memory.Turns.Select(turn => new AgentWorkTurn(turn.Tool, turn.Arguments, turn.Result, turn.ByCode))]);
    }
}

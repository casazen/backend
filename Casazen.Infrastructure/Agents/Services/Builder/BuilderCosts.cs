using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Services;
using Casazen.Infrastructure.Agents.Services.Steps;

namespace Casazen.Infrastructure.Agents.Services.Builder;

/// <summary>The AI tokens a flow is expected to use. <see cref="IsMeasured"/> when they come from finished cases of the same work and not from the plan.</summary>
internal sealed record BuilderEstimate(long PerCase, int CasesPerMonth, bool IsMeasured)
{
    public long PerMonth => PerCase * CasesPerMonth;

    public string Basis => PerCase == 0 ? "none" : IsMeasured ? "measured" : "estimated";
}

/// <summary>What a flow will cost, counted by the code before it is switched on. It compares two ways to do the same job: it is not the bill.</summary>
internal static class BuilderCosts
{
    private const int StaysPerHouse = 4;
    private const int CasesOnRequest = 4;
    private const double WeeksPerMonth = 30 / 7d;
    private const int DaysPerWeek = 7;

    private const int TokensPerResult = 250;
    private const int TokensPerAnswer = 120;
    private const int MostDecisions = 8;

    // What follows a refusal or a delay runs in few of the cases.
    private const double RareShare = 0.25;

    public static BuilderEstimate Of(AgentFlowDefinition definition, BuilderContext context, IReadOnlyList<Guid>? houses)
    {
        var agents = definition.Steps.Where(step => step.Kind == AgentStepKind.Agent).ToList();
        if (agents.Count == 0)
            return new BuilderEstimate(0, CasesOf(definition, context, houses), IsMeasured: false);

        var measured = context.Flows.FirstOrDefault(flow => flow.Stats.TokensPerCase is not null && WorkOf(flow.Definition).SequenceEqual(WorkOf(definition)))?.Stats.TokensPerCase;
        var estimated = agents.Sum(step => OfStep(step, context.Abilities));
        if (definition.Limits is { MaxTokens: > 0 and var most })
            estimated = Math.Min(estimated, most);
        return new BuilderEstimate(measured ?? estimated, CasesOf(definition, context, houses), measured is not null);
    }

    /// <summary>Every decision reads again the instructions, the functions and what was found until then.</summary>
    public static long OfStep(AgentFlowStep step, BuilderAbilities abilities)
    {
        var skills = abilities.Skills.Where(skill => step.Skills.Contains(skill.Name)).ToDictionary(skill => skill.Name, StringComparer.Ordinal);
        var alwaysThere = AiTokenEstimator.Estimate(AgentStepPrompt.SystemOf(step, new Known(skills))) + AiTokenEstimator.Estimate(step.Message ?? string.Empty)
                          + step.Tools.Select(abilities.Find).OfType<AgentToolDescriptor>().Sum(tool => AiTokenEstimator.Estimate(tool.Description) + AiTokenEstimator.Estimate(tool.InputSchema));
        var decisions = Math.Clamp(step.Tools.Count + 1, 1, MostDecisions);
        var tokens = (decisions * (alwaysThere + TokensPerAnswer)) + (TokensPerResult * decisions * (decisions - 1) / 2);
        return IsRare(step) ? (long)(tokens * RareShare) : tokens;
    }

    public static bool IsRare(AgentFlowStep step) => step.When is { } when && AgentFlowCondition.Parse(when) is { Negated: false } condition
        && (condition.StepOutcome is AgentStepOutcome.Rejected or AgentStepOutcome.Failed || condition.Code.EndsWith("at_risk", StringComparison.Ordinal));

    private static int CasesOf(AgentFlowDefinition definition, BuilderContext context, IReadOnlyList<Guid>? houses)
    {
        var schedules = definition.Triggers.Where(start => start.Kind == AgentTriggerKind.Schedule).Sum(start => (start.Days.Count == 0 ? DaysPerWeek : start.Days.Count) * WeeksPerMonth);
        var events = definition.Triggers.Where(start => start.Kind == AgentTriggerKind.Event).Select(start => start.Event).ToHashSet(StringComparer.Ordinal);
        if (events.Count == 0)
            return schedules > 0 ? (int)Math.Round(schedules) : CasesOnRequest;

        var seen = context.Flows.Where(flow => flow.Stats.Total30Days > 0 && flow.Definition.Triggers.Any(start => start.Event is { } name && events.Contains(name))).Select(flow => flow.Stats.Total30Days).DefaultIfEmpty(0).Max();

        // More starts on one stay are the same case, looked at again.
        return (int)Math.Round(schedules) + (seen > 0 ? seen : StaysPerHouse * Math.Max(1, houses?.Count ?? context.Places.Houses.Count));
    }

    private static List<string> WorkOf(AgentFlowDefinition definition) =>
        [.. definition.Steps.Where(step => step.Kind == AgentStepKind.Agent).Select(step => string.Join(',', step.Tools.Order(StringComparer.Ordinal))).Order(StringComparer.Ordinal)];

    private sealed class Known(IReadOnlyDictionary<string, AgentSkill> skills) : IAgentSkillCatalog
    {
        public IReadOnlyCollection<string> Names => [.. skills.Keys];

        public AgentSkill? Find(string name) => skills.GetValueOrDefault(name);
    }
}

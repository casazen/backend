using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Features;
using Casazen.Infrastructure.Agents.Services.Checks;
using Casazen.Infrastructure.Agents.Tools;

namespace Casazen.Infrastructure.Agents.Services;

/// <summary>Rules only, no model: which way a month takes, whether its receipt is the right one and who has to look at it are facts, not opinions.</summary>
public sealed class IstatMonthFlow : IAgentFlowTemplateSource
{
    public const string Key = "istat-month";

    // Both days come before the fifth of any month, the first deadline of the regions, and the second one looks again at what the first left open.
    public static readonly IReadOnlyList<int> Days = [(int)DayOfWeek.Monday, (int)DayOfWeek.Thursday];

    // A person has to answer the question and to let CasaZen in the site.
    public const string Morning = "09:30";

    public const string RoutesStep = "strade";

    public const string SendStep = "invia";

    private const string Texts = "AgentTemplateIstatMonth";

    private const string RoutesScript =
        """
        const plan = casazen.istat.month.routes({});
        return { month: plan.month, nothingToDo: plan.nothingToDo, routes: plan.routes };
        """;

    public AgentFlowTemplate Template { get; } = new(
        Key, ComplianceAgentTexts.Of(Texts), ComplianceAgentTexts.Of($"{Texts}Description"), [FeatureFlags.AgentEngine, FeatureFlags.AgentScripts]);

    public AgentFlowDefinition DefinitionOf(string language, decimal? maxAmount) => new()
    {
        Goal = new AgentFlowGoal
        {
            Text = ComplianceAgentTexts.Get($"{Texts}Goal", language),
            Checks = [IstatMonthAccountedCheck.Name, AgentFlowPlanner.StepsCompletedCheck],
        },
        Triggers = [new AgentFlowTrigger { Kind = AgentTriggerKind.Schedule, Days = Days, Time = Morning }],
        Steps =
        [
            new AgentFlowStep { Key = RoutesStep, Kind = AgentStepKind.Script, Script = RoutesStep, Name = ComplianceAgentTexts.Of($"{Texts}StepRoutes") },
            new AgentFlowStep
            {
                Key = SendStep,
                Kind = AgentStepKind.Builtin,
                Target = IstatMonthJob.Name,
                After = [RoutesStep],
                When = $"step.{RoutesStep}.ok",
                Name = ComplianceAgentTexts.Of($"{Texts}StepSend"),
                Tools = [IstatMonthDesk.SendTool, IstatMonthDesk.HandOverTool],
            },
        ],
        Loop = new AgentFlowLoop { Kind = "scheduled", OnTransientError = AgentLoopRules.RetryOnce, OnFailure = AgentLoopRules.Continue },
        Limits = new AgentFlowLimits { MaxSteps = 50, MaxTokens = 0, MaxAmount = maxAmount },
    };

    public IReadOnlyList<AgentScriptDraft> ScriptsOf(string language) =>
        [new(RoutesStep, RoutesScript, ComplianceAgentTexts.Get($"{Texts}ScriptRoutes", language), [IstatMonthDesk.RoutesTool])];
}

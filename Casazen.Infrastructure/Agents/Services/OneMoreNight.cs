using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Agents.Services;
using Casazen.Core.Features;
using Casazen.Infrastructure.Agents.Services.Checks;
using Casazen.Infrastructure.Agents.Tools;
using Casazen.Infrastructure.Messages.Services;

namespace Casazen.Infrastructure.Agents.Services;

/// <summary>
/// One agent reads the guest and has no way to write to anybody. Another one, who never sees the message, checks the dates and makes the offer. The guest's yes changes the stay, not an
/// agent.
/// </summary>
internal static class OneMoreNight
{
    public const string Key = "one-more-night";

    public const string ReadStep = "leggi";
    public const string OfferStep = "offerta";
    public const string ToldStep = "avvisato";
    public const string AnswerStep = "risposta";

    private const string Texts = "AgentTemplateOneMoreNight";

    public static AgentFlowTemplate Template { get; } = new(Key, AgentStayTexts.Of(Texts), AgentStayTexts.Of($"{Texts}Description"), [FeatureFlags.AgentEngine, FeatureFlags.GuestPortal]);

    public static AgentFlowDefinition DefinitionOf(string language, decimal? maxAmount)
    {
        string Text(string name) => AgentStayTexts.Get(name, language);
        const string wanted = $"not:step.{ReadStep}.rejected";

        return new AgentFlowDefinition
        {
            Goal = new AgentFlowGoal { Text = Text($"{Texts}Goal"), Checks = [AgentFlowPlanner.StepsCompletedCheck] },
            Triggers = [new AgentFlowTrigger { Kind = AgentTriggerKind.Event, Event = GuestConversationDesk.MessageReceived }],
            Steps =
            [
                new AgentFlowStep
                {
                    Key = ReadStep,
                    Kind = AgentStepKind.Agent,
                    AgentName = AgentCatalogTexts.Get("AgentSpecialistGuests", language),
                    Name = AgentStayTexts.Of($"{Texts}StepRead"),
                    Message = Text($"{Texts}TaskRead"),
                    Skills = [AgentStaySkillNames.Converse],
                    Tools = [GuestReadMessageTool.Name],
                },
                new AgentFlowStep
                {
                    Key = OfferStep,
                    Kind = AgentStepKind.Agent,
                    After = [ReadStep],
                    When = wanted,
                    AgentName = AgentCatalogTexts.Get("AgentSpecialistBookings", language),
                    Name = AgentStayTexts.Of($"{Texts}StepOffer"),
                    Message = Text($"{Texts}TaskOffer"),
                    Skills = [AgentStaySkillNames.ChangeStay],
                    Tools = [StayCheckChangeTool.Name, StayOfferChangeTool.Name, StaySayNotPossibleTool.Name],
                },
                new AgentFlowStep
                {
                    Key = ToldStep,
                    Kind = AgentStepKind.Check,
                    After = [OfferStep],
                    When = wanted,
                    Name = AgentStayTexts.Of($"{Texts}StepTold"),
                    Input = [GuestAnsweredCheck.Name],
                    OnReject = new AgentFlowReject(OfferStep, 1),
                },
                new AgentFlowStep
                {
                    Key = AnswerStep,
                    Kind = AgentStepKind.Check,
                    After = [ToldStep],
                    When = wanted,
                    Name = AgentStayTexts.Of($"{Texts}StepAnswer"),
                    Input = [StayOfferAnsweredCheck.Name],
                },
            ],
            Loop = new AgentFlowLoop { Kind = "event", MaxAiDecisions = 12, MaxRevisions = 1, OnTransientError = AgentLoopRules.RetryOnce, OnFailure = AgentLoopRules.HandOver },
            Limits = new AgentFlowLimits { MaxSteps = 20, MaxTokens = 60_000, MaxAmount = maxAmount },
            Ask = [AgentReasons.ToolAmountOverLimit],
        };
    }
}

/// <summary>The guide of one house, written with the person who starts it. Every question is one wait of the flow, and what was saved stays when the person stops.</summary>
internal static class HouseGuideByQuestions
{
    public const string Key = "house-guide";

    public const string WriteStep = "guida";
    public const string FinishedStep = "completa";

    private const string Texts = "AgentTemplateHouseGuide";

    public static AgentFlowTemplate Template { get; } = new(Key, AgentStayTexts.Of(Texts), AgentStayTexts.Of($"{Texts}Description"), [FeatureFlags.AgentEngine, FeatureFlags.GuestPortal]);

    public static AgentFlowDefinition DefinitionOf(string language, decimal? maxAmount) => new()
    {
        Goal = new AgentFlowGoal { Text = AgentStayTexts.Get($"{Texts}Goal", language), Checks = [AgentFlowPlanner.StepsCompletedCheck] },
        Steps =
        [
            new AgentFlowStep
            {
                Key = WriteStep,
                Kind = AgentStepKind.Agent,
                AgentName = AgentCatalogTexts.Get("AgentSpecialistGuests", language),
                Name = AgentStayTexts.Of($"{Texts}StepWrite"),
                Message = AgentStayTexts.Get($"{Texts}TaskWrite", language),
                Skills = [AgentStaySkillNames.WriteGuide],
                Tools = [GuideStatusTool.Name, GuideSaveSectionTool.Name],
            },
            new AgentFlowStep
            {
                Key = FinishedStep,
                Kind = AgentStepKind.Check,
                After = [WriteStep],
                Name = AgentStayTexts.Of($"{Texts}StepFinished"),
                Input = [GuideFinishedCheck.Name],
                OnReject = new AgentFlowReject(WriteStep, 1),
            },
        ],
        Loop = new AgentFlowLoop { Kind = "event", MaxAiDecisions = 20, MaxRevisions = 1, OnTransientError = AgentLoopRules.RetryOnce, OnFailure = AgentLoopRules.HandOver },
        Limits = new AgentFlowLimits { MaxSteps = 40, MaxTokens = 150_000, MaxAmount = maxAmount },
        Ask = [AgentReasons.ToolAmountOverLimit],
    };
}

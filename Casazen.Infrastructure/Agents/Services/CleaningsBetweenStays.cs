using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Agents.Services;
using Casazen.Core.Cleaning;
using Casazen.Core.Features;
using Casazen.Infrastructure.Agents.Services.Checks;
using Casazen.Infrastructure.Agents.Tools;

namespace Casazen.Infrastructure.Agents.Services;

/// <summary>
/// One operating agent and controls in code: the agent only chooses whom to ask and what to answer, the engine decides when the work is good, when it goes back and when a person is
/// called. The same agent tells the guest at the end, with that one tool in its hands: it works only when guests arrive on the day of the cleaning.
/// </summary>
internal static class CleaningsBetweenStays
{
    public const string Key = "cleanings-between-stays";

    public const string OrganizeStep = "pulizie";
    public const string AcceptedStep = "accettata";
    public const string DoneStep = "lavoro";
    public const string GuestStep = "ospite";
    public const string ToldStep = "avvisato";

    private const string Texts = "AgentTemplateCleaningsBetweenStays";
    private const int Revisions = 3;

    public static AgentFlowTemplate Template { get; } = new(Key, AgentCatalogTexts.Of(Texts), AgentCatalogTexts.Of($"{Texts}Description"), [FeatureFlags.AgentEngine]);

    public static AgentFlowDefinition DefinitionOf(string language, decimal? maxAmount)
    {
        string Text(string name) => AgentCatalogTexts.Get(name, language);

        return new AgentFlowDefinition
        {
            Goal = new AgentFlowGoal
            {
                Text = Text($"{Texts}Goal"),
                Checks = [CleaningAcceptedCheck.Name, CleaningCompletedCheck.Name, CleaningPhotosPresentCheck.Name, GuestsInformedCheck.Name],
                Deadline = new AgentFlowDeadline(AgentDeadlineAnchors.NextArrival, (int)CleaningCaseRules.HandOverMargin.TotalMinutes),
            },
            // The later starts are for the stays booked at the last minute, which the first one comes too early for. A stay already looked after is not opened again.
            Triggers = [Before(48), Before(24), new AgentFlowTrigger { Kind = AgentTriggerKind.Event, Event = "checkoutOccurred" }],
            Steps =
            [
                new AgentFlowStep
                {
                    Key = OrganizeStep,
                    Kind = AgentStepKind.Agent,
                    AgentName = Text("AgentSpecialistCleaning"),
                    Name = AgentCatalogTexts.Of($"{Texts}StepOrganize"),
                    Message = Text($"{Texts}TaskOrganize"),
                    Skills = AgentSpecialistCatalog.Find(AgentSpecialistKeys.Cleaning)!.Skills,
                    Tools = AgentSpecialistCatalog.Find(AgentSpecialistKeys.Cleaning)!.Tools,
                },
                new AgentFlowStep
                {
                    Key = AcceptedStep,
                    Kind = AgentStepKind.Check,
                    After = [OrganizeStep],
                    Name = AgentCatalogTexts.Of($"{Texts}StepAccepted"),
                    Input = [CleaningAcceptedCheck.Name],
                    OnReject = new AgentFlowReject(OrganizeStep, Revisions),
                },
                new AgentFlowStep
                {
                    Key = DoneStep,
                    Kind = AgentStepKind.Check,
                    After = [AcceptedStep],
                    Name = AgentCatalogTexts.Of($"{Texts}StepDone"),
                    Input = [CleaningCompletedCheck.Name, CleaningPhotosPresentCheck.Name],
                    OnReject = new AgentFlowReject(OrganizeStep, Revisions),
                },
                new AgentFlowStep
                {
                    Key = GuestStep,
                    Kind = AgentStepKind.Agent,
                    After = [DoneStep],
                    When = $"not:{GuestsInformedCheck.Name}",
                    AgentName = Text("AgentSpecialistCleaning"),
                    Name = AgentCatalogTexts.Of($"{Texts}StepGuest"),
                    Message = Text($"{Texts}TaskGuest"),
                    Skills = [AgentSkillNames.GuestNotice],
                    Tools = [GuestHouseNoticeTool.Name],
                },
                new AgentFlowStep
                {
                    Key = ToldStep,
                    Kind = AgentStepKind.Check,
                    After = [GuestStep],
                    Name = AgentCatalogTexts.Of($"{Texts}StepTold"),
                    Input = [GuestsInformedCheck.Name],
                    OnReject = new AgentFlowReject(GuestStep, Revisions),
                },
            ],
            Loop = new AgentFlowLoop { Kind = "event", MaxAiDecisions = 20, MaxRevisions = Revisions, OnTransientError = AgentLoopRules.RetryOnce, OnFailure = AgentLoopRules.HandOver },
            Limits = new AgentFlowLimits { MaxSteps = 40, MaxTokens = 100_000, MaxAmount = maxAmount },
            Ask = [AgentReasons.ToolAmountOverLimit, CleaningAtRiskCheck.Name, CleaningPhotosMissingCheck.Name],
        };
    }

    private static AgentFlowTrigger Before(int hours) => new() { Kind = AgentTriggerKind.Event, Event = "beforeCheckout", OffsetHours = hours };
}

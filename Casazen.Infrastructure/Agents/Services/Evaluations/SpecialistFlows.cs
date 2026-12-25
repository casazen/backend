using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Agents.Services;
using Casazen.Infrastructure.Agents.Services.Checks;
using Casazen.Infrastructure.Messages.Services;

namespace Casazen.Infrastructure.Agents.Services.Evaluations;

/// <summary>A specialist as the catalog gives it to anybody who builds a flow, with all its tools and one thing to do.</summary>
public static class SpecialistFlows
{
    public const string WorkStep = "lavora";

    public static AgentFlowDefinition Works(string specialistKey, string request, AgentFlowStep? control = null)
    {
        var specialist = AgentSpecialistCatalog.Find(specialistKey) ?? throw new ArgumentException("No specialist has this name.", nameof(specialistKey));
        var work = new AgentFlowStep { Key = WorkStep, Kind = AgentStepKind.Agent, AgentName = "Specialista", Message = request, Skills = specialist.Skills, Tools = specialist.Tools };
        return new AgentFlowDefinition
        {
            Goal = new AgentFlowGoal { Text = "La richiesta è conclusa.", Checks = [AgentFlowPlanner.StepsCompletedCheck] },
            Steps = control is null ? [work] : [work, control],
            Loop = new AgentFlowLoop { Kind = "interactive", MaxAiDecisions = 20, MaxRevisions = 1, OnTransientError = AgentLoopRules.RetryOnce, OnFailure = AgentLoopRules.HandOver },
            Limits = new AgentFlowLimits { MaxSteps = 50, MaxTokens = AgentFlowDefinitionValidator.HighestTokenLimit },
            Ask = [AgentReasons.ToolAmountOverLimit],
        };
    }

    /// <summary>The same work sent back once when what it was asked for is not there.</summary>
    public static AgentFlowDefinition WorksUntil(string specialistKey, string request, string check) =>
        Works(specialistKey, request, new AgentFlowStep { Key = "controlla", Kind = AgentStepKind.Check, After = [WorkStep], Input = [check], OnReject = new AgentFlowReject(WorkStep, 1) });

    /// <summary>Answers a guest at every message, and only when the house says what to answer.</summary>
    public static AgentFlowDefinition AnswersGuests { get; } = new()
    {
        Goal = new AgentFlowGoal { Text = "Ogni ospite riceve una risposta.", Checks = [AgentFlowPlanner.StepsCompletedCheck] },
        Triggers = [new AgentFlowTrigger { Kind = AgentTriggerKind.Event, Event = GuestConversationDesk.MessageReceived }],
        Steps =
        [
            new AgentFlowStep
            {
                Key = "risponde",
                Kind = AgentStepKind.Agent,
                AgentName = "Ospiti",
                Message = "Leggi il messaggio dell’ospite e rispondi se CasaZen conosce la risposta.",
                Skills = AgentSpecialistCatalog.Find(AgentSpecialistKeys.Guests)!.Skills,
                Tools = AgentSpecialistCatalog.Find(AgentSpecialistKeys.Guests)!.Tools,
            },
            new AgentFlowStep { Key = "risposto", Kind = AgentStepKind.Check, After = ["risponde"], Input = [GuestAnsweredCheck.Name], OnReject = new AgentFlowReject("risponde", 1) },
        ],
        Loop = new AgentFlowLoop { Kind = "event", MaxAiDecisions = 12, MaxRevisions = 1, OnTransientError = AgentLoopRules.RetryOnce, OnFailure = AgentLoopRules.HandOver },
        Limits = new AgentFlowLimits { MaxSteps = 20, MaxTokens = 200_000 },
        Ask = [AgentReasons.ToolAmountOverLimit],
    };
}

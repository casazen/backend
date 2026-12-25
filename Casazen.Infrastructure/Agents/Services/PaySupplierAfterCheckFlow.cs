using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Features;
using Casazen.Infrastructure.Agents.Services.Checks;
using Casazen.Infrastructure.Agents.Tools;

namespace Casazen.Infrastructure.Agents.Services;

/// <summary>Rules only, no model: photos, list and hours are counted, and the person pays. The two endings are two steps so that the history says which one it was.</summary>
public sealed class PaySupplierAfterCheckFlow : IAgentFlowTemplateSource
{
    public const string Key = "pay-supplier-after-check";

    public const string CheckStep = "controllo";

    public const string PrepareStep = "prepara";

    public const string TellStep = "avvisa";

    private const string Texts = "AgentTemplatePaySupplier";

    public AgentFlowTemplate Template { get; } = new(Key, SupplierPaymentAgentTexts.Of(Texts), SupplierPaymentAgentTexts.Of($"{Texts}Description"), [FeatureFlags.AgentEngine]);

    public AgentFlowDefinition DefinitionOf(string language, decimal? maxAmount) => new()
    {
        Goal = new AgentFlowGoal { Text = SupplierPaymentAgentTexts.Get($"{Texts}Goal", language), Checks = [AgentFlowPlanner.StepsCompletedCheck] },
        Triggers = [new AgentFlowTrigger { Kind = AgentTriggerKind.Event, Event = AgentVocabulary.NameOf(RoutineEventType.ActivityCompleted) }],
        Steps =
        [
            new AgentFlowStep { Key = CheckStep, Kind = AgentStepKind.Check, Input = [SupplierWorkCheck.Name], Name = SupplierPaymentAgentTexts.Of($"{Texts}StepCheck") },
            PaymentStep(PrepareStep, "ok", "StepPrepare"),
            PaymentStep(TellStep, "rejected", "StepTell"),
        ],
        Limits = new AgentFlowLimits { MaxSteps = 12, MaxTokens = 0, MaxAmount = maxAmount },
    };

    public IReadOnlyList<AgentScriptDraft> ScriptsOf(string language) => [];

    private static AgentFlowStep PaymentStep(string key, string outcome, string name) => new()
    {
        Key = key,
        Kind = AgentStepKind.Builtin,
        Target = SupplierPaymentWork.Name,
        After = [CheckStep],
        When = $"step.{CheckStep}.{outcome}",
        Name = SupplierPaymentAgentTexts.Of($"{Texts}{name}"),
        Tools = [SupplierPaymentPrepareTool.Name],
    };
}

using Casazen.Core.Assistant;
using Casazen.Core.Entities.Enums;

namespace Casazen.Core.Services;

/// <summary>
/// Whether a draft of the assistant may be sent to the guest by itself. The gate decides only; the pipeline sends. The registered gate is
/// <c>ThresholdAutoSendGate</c> (<see cref="Casazen.Core.Assistant.AutoSendRules"/>): it refuses everything while <c>Features:AssistantAutoSend</c> is off, and
/// a refused draft goes to the approval queue.
/// </summary>
public interface IAutoSendGate
{
    Task<AutoSendVerdict> EvaluateAsync(AutoSendContext context, CancellationToken ct);
}

/// <summary>
/// What the gate judges a draft by: the organization and the property, the conversation, the situation with its effective mode and the start of its trust period (<c>null</c> is an
/// unknown start, never an elapsed period: <see cref="AssistantModeRules.TrustPeriodElapsed"/>), the urgency, the sensitive categories of the message and of the situation, the intents,
/// the confidence, the rules in force (threshold, hours) and the instant. <paramref name="Simulation"/> is true when the simulator asks: nothing will be sent either way.
/// <paramref name="SourcesConflict"/> is true when the facts the draft was built on disagree (the listing and the house guide, or the model reported it).
/// </summary>
public sealed record AutoSendContext(
    Guid OrgId,
    Guid PropertyId,
    string? ThreadKey,
    AssistantSituation Situation,
    AssistantMode Mode,
    DateTime? ModeSince,
    AssistantUrgency Urgency,
    SensitiveCategory SensitiveCategories,
    IReadOnlyList<string> IntentFlags,
    AssistantConfidenceScore Confidence,
    EffectiveAssistantRules Rules,
    bool FromTemplate,
    bool Simulation,
    DateTime AtUtc,
    bool SourcesConflict = false);

public sealed record AutoSendVerdict(bool Allowed, IReadOnlyList<string> FailureCodes)
{
    public const string NotEnabledCode = "auto_send_not_enabled";

    public const string AgentAnswersCode = "agent_answers";

    public static AutoSendVerdict Refused(params string[] codes) => new(false, codes);
}
